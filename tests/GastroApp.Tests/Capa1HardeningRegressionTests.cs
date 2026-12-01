using System.Data;
using System.Data.Common;
using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class Capa1HardeningRegressionTests
{
    private sealed class SqliteDbContextFactory : IDbContextFactory<GastroDbContext>
    {
        private readonly DbContextOptions<GastroDbContext> _options;

        public SqliteDbContextFactory(DbContextOptions<GastroDbContext> options)
        {
            _options = options;
        }

        public GastroDbContext CreateDbContext() => new(_options);
    }

    private sealed class FullTenantCircuit
    {
        public AuthService Auth { get; }
        public PlanAccessService PlanAccess { get; }
        public ITenantStorageAccessor Accessor { get; }
        public ProductCategoryService Categories { get; }
        public ProductService Products { get; }
        public SupplierService Suppliers { get; }
        public IngredientService Ingredients { get; }
        public RecipeService Recipes { get; }
        public InvoiceService Invoices { get; }
        public StockCountService StockCounts { get; }
        public SaleService Sales { get; }
        public SaleHistoryService SaleHistory { get; }
        public CashRegisterService Cash { get; }
        public BusinessSettingsService BusinessSettings { get; }
        public UserService Users { get; }
        public DataResetService DataReset { get; }

        public FullTenantCircuit(
            DataStorageService legacyStorage,
            IAuthSessionStore sessionStore,
            TenantWorkspaceRegistry registry)
        {
            Auth = new AuthService(legacyStorage, sessionStore);
            PlanAccess = new PlanAccessService(Auth);
            Accessor = new TenantStorageAccessor(Auth, legacyStorage, registry, PlanAccess);
            Categories = new ProductCategoryService(Accessor);
            Products = new ProductService(Accessor);
            Suppliers = new SupplierService(Accessor);
            Ingredients = new IngredientService(Accessor);
            Recipes = new RecipeService(Accessor);
            Invoices = new InvoiceService(Accessor, Ingredients, Recipes);
            StockCounts = new StockCountService(Accessor, Ingredients);
            Sales = new SaleService(Accessor, Recipes, Ingredients);
            SaleHistory = new SaleHistoryService(Accessor);
            Cash = new CashRegisterService(Accessor, Sales);
            BusinessSettings = new BusinessSettingsService(Accessor, Recipes);
            Users = new UserService(Accessor);
            DataReset = new DataResetService(Accessor);
        }
    }

    private static async Task<(SqliteConnection Connection, IDbContextFactory<GastroDbContext> Factory)> CreateMigratedFactoryAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<GastroDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        IDbContextFactory<GastroDbContext> factory = new SqliteDbContextFactory(options);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        return (connection, factory);
    }

    [Fact]
    public async Task B1_UserCreationAcrossRegistrationTenantUserServiceAndUserService_NeverCollidesOnPrimaryKey()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var tenantUsers = new TenantUserService(factory, registry);
        var registration = new TenantRegistrationService(factory, registry);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        // Register tenant A and load its workspace cache BEFORE tenant B registers.
        var regA = await registration.RegisterBusinessAsync("Café Uno", "cafe-uno", "owner_a", "Secreta123", "Uno", TaxCondition.Monotributista);
        var circuitA = new FullTenantCircuit(legacyStorage, sessionStore, registry);
        Assert.True(circuitA.Auth.Login("cafe-uno", "owner_a", "Secreta123"));
        Assert.Single(circuitA.Users.GetAll());

        // Tenant B registers directly via EF (allocating Users.Id = 2) and adds another user via TenantUserService (Users.Id = 3).
        var regB = await registration.RegisterBusinessAsync("Café Dos", "cafe-dos", "owner_b", "Secreta123", "Dos", TaxCondition.Monotributista);
        var cashierB = await tenantUsers.CreateUserAsync(regB.Business.Id, "cajero_b", "Secreta123", UserRole.Cashier, "Cajero B", regB.MainBranch.Id);

        // Tenant A now adds a user via UserService.Add — must allocate an ID strictly beyond DB max without PK_Users collision.
        var staffA = new User { Username = "mozo_a", PasswordHash = "Secreta123", Role = UserRole.Employee };
        circuitA.Users.Add(staffA);

        Assert.True(staffA.Id > cashierB.Id);
        Assert.NotEqual(regA.Owner.Id, staffA.Id);
        Assert.NotEqual(regB.Owner.Id, staffA.Id);

        await using var verifyDb = await factory.CreateDbContextAsync();
        Assert.Equal(4, await verifyDb.Users.CountAsync());
    }

    [Fact]
    public async Task B2_TenantUserServiceMutations_RefreshCachedWorkspaceAndSurviveSnapshotSaves()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var tenantUsers = new TenantUserService(factory, registry);
        var registration = new TenantRegistrationService(factory, registry);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        var reg = await registration.RegisterBusinessAsync("Bistro Vivo", "bistro-vivo", "owner", "Secreta123", "Dueño", TaxCondition.Monotributista);
        var circuit = new FullTenantCircuit(legacyStorage, sessionStore, registry);
        Assert.True(circuit.Auth.Login("bistro-vivo", "owner", "Secreta123"));

        // Warm the workspace cache.
        Assert.Single(circuit.Users.GetAll());

        // Create a user via TenantUserService while workspace is already cached.
        var manager = await tenantUsers.CreateUserAsync(
            reg.Business.Id,
            "encargado",
            "Secreta123",
            UserRole.Manager,
            "Encargado",
            reg.MainBranch.Id,
            actor: reg.Owner);

        // Cached workspace must immediately see the new user.
        Assert.Contains(circuit.Users.GetAll(), u => u.Id == manager.Id && u.IsActive && u.Role == UserRole.Manager);

        // Trigger a full workspace snapshot save; the new user must NOT be deleted by SyncUsers.
        circuit.Categories.Add(new ProductCategory { Name = "Cafetería" });

        await using (var db = await factory.CreateDbContextAsync())
        {
            var persisted = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == manager.Id);
            Assert.NotNull(persisted);
            Assert.True(persisted!.IsActive);
            Assert.Equal(UserRole.Manager, persisted.Role);
        }

        // Change role and deactivate via TenantUserService; cached workspace must reflect immediately and survive next save.
        await tenantUsers.ChangeRoleAsync(reg.Business.Id, manager.Id, UserRole.Cashier, reg.Owner);
        Assert.Equal(UserRole.Cashier, circuit.Users.GetById(manager.Id)!.Role);

        await tenantUsers.SetUserActiveAsync(reg.Business.Id, manager.Id, isActive: false, reg.Owner);
        Assert.False(circuit.Users.GetById(manager.Id)!.IsActive);

        circuit.Categories.Add(new ProductCategory { Name = "Pastelería" });

        await using (var db = await factory.CreateDbContextAsync())
        {
            var persisted = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == manager.Id);
            Assert.NotNull(persisted);
            Assert.False(persisted!.IsActive);
            Assert.Equal(UserRole.Cashier, persisted.Role);
        }
    }

    [Fact]
    public async Task B3_SnapshotSave_PreservesPosCartDraftsAndSiblingBranchOperationalData()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var tenantUsers = new TenantUserService(factory, registry);
        var registration = new TenantRegistrationService(factory, registry);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var posCarts = new PostgresPosCartStore(factory);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        var reg = await registration.RegisterBusinessAsync("Multi Sucursal", "multi-sucursal", "owner", "Secreta123", "Dueño", TaxCondition.Monotributista);
        await tenants.UpdatePlanAsync(reg.Business.Id, PlanTier.Local, SubscriptionStatus.Active, null, null);

        // Add a second branch and a branch-2 user.
        Branch branch2;
        await using (var db = await factory.CreateDbContextAsync())
        {
            branch2 = new Branch
            {
                BusinessId = reg.Business.Id,
                Code = "suc-2",
                Name = "Sucursal Norte",
                IsMain = false,
                IsActive = true,
                CreatedAtUtc = DateTime.UtcNow
            };
            db.Branches.Add(branch2);
            await db.SaveChangesAsync();
        }

        var userBranch2 = await tenantUsers.CreateUserAsync(reg.Business.Id, "encargado2", "Secreta123", UserRole.Owner, "Encargado 2", branch2.Id);

        var circuitBranch1 = new FullTenantCircuit(legacyStorage, sessionStore, registry);
        var circuitBranch2 = new FullTenantCircuit(legacyStorage, sessionStore, registry);
        Assert.True(circuitBranch1.Auth.Login("multi-sucursal", "owner", "Secreta123"));
        Assert.True(circuitBranch2.Auth.Login("multi-sucursal", "encargado2", "Secreta123"));

        // Seed a shared supplier and a branch-2 invoice + open cash register.
        var sup = new Supplier { Name = "Proveedor Central", Cuit = "30712345671", TaxCondition = TaxCondition.Monotributista };
        circuitBranch2.Suppliers.Add(sup);

        var ing2 = new Ingredient { Name = "Harina Suc2", Unit = "kg", IsActive = true };
        circuitBranch2.Ingredients.Add(ing2, circuitBranch2.Auth.CurrentUser);

        circuitBranch2.Invoices.Add(new Invoice
        {
            Date = DateTime.Today,
            SupplierId = sup.Id,
            InvoiceNumber = "C-0002-00000001",
            Type = InvoiceType.C,
            Items = new List<InvoiceItem>
            {
                new() { IngredientId = ing2.Id, IngredientName = ing2.Name, Quantity = 10m, Unit = "kg", UnitPrice = 1000m }
            }
        }, circuitBranch2.Auth.CurrentUser);
        circuitBranch2.Cash.Open(2500m);

        // Save an active POS cart draft on Branch 1.
        var cart = new Sale
        {
            Items = new List<SaleItem>
            {
                new() { ProductId = 99, ProductName = "Café Doble", Price = 3000m, Quantity = 2 }
            }
        };
        posCarts.SaveActiveCart(circuitBranch1.Auth.CurrentUser!, cart, Guid.NewGuid(), reg.MainBranch.Id);

        // Trigger a snapshot save on Branch 1 (must NOT wipe Branch 1 PosCartDrafts or Branch 2 registers/invoices/ingredients!).
        circuitBranch1.Categories.Add(new ProductCategory { Name = "Bebidas" });

        var activeDraftAfterSave = posCarts.GetActiveCart(circuitBranch1.Auth.CurrentUser!, reg.MainBranch.Id);
        Assert.NotNull(activeDraftAfterSave);
        Assert.Single(activeDraftAfterSave!.Cart.Items);
        Assert.Equal("Café Doble", activeDraftAfterSave.Cart.Items[0].ProductName);

        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Equal(1, await db.CashRegisters.CountAsync(r => r.BusinessId == reg.Business.Id && r.BranchId == branch2.Id && r.IsOpen));
            Assert.Equal(1, await db.Invoices.CountAsync(i => i.BusinessId == reg.Business.Id && i.BranchId == branch2.Id));
            Assert.Equal(1, await db.Ingredients.CountAsync(i => i.BusinessId == reg.Business.Id && i.BranchId == branch2.Id));
            // Branch 2 user's DefaultBranchId must remain branch2.Id, not overwritten by Branch 1 save.
            var persistedUser2 = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userBranch2.Id);
            Assert.Equal(branch2.Id, persistedUser2.DefaultBranchId);
        }
    }

    [Fact]
    public async Task B4_DomainServices_EnforcePlanTierAndActiveSubscriptionOnServiceBoundaries()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var tenantUsers = new TenantUserService(factory, registry);
        var registration = new TenantRegistrationService(factory, registry);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        // 1. Tier 1 (Recetas) active trial: Recipes/Catalog allowed, POS & Cash services denied.
        var reg = await registration.RegisterBusinessAsync("Solo Recetas", "solo-recetas", "owner", "Secreta123", "Dueño", TaxCondition.Monotributista);
        var circuit = new FullTenantCircuit(legacyStorage, sessionStore, registry);
        Assert.True(circuit.Auth.Login("solo-recetas", "owner", "Secreta123"));
        var owner = circuit.Auth.CurrentUser!;

        var cat = new ProductCategory { Name = "Insumos" };
        circuit.Categories.Add(cat);
        Assert.Single(circuit.Categories.GetAll());

        Assert.Throws<PlanAccessDeniedException>(() => circuit.Cash.Open(1000m));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.Sales.Add(new Sale
        {
            Items = new List<SaleItem> { new() { ProductId = 1, ProductName = "Test", Price = 100m, Quantity = 1 } },
            Payments = new List<SalePayment> { new() { PaymentMethod = PaymentMethod.Cash, Amount = 100m, ReceivedAmount = 100m } }
        }, owner));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.Cash.GetHistory(new CashHistoryFilter(), owner));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.SaleHistory.GetHistory(new SaleHistoryFilter(), owner));
        Assert.False(circuit.Cash.IsOpen());
        Assert.Empty(circuit.Sales.GetAll());

        // 2. Expired trial: ALL mutating services (including Recipes, FiscalSettings, Users, DataReset) must fail closed.
        await tenants.UpdatePlanAsync(
            reg.Business.Id,
            PlanTier.Recetas,
            SubscriptionStatus.Trial,
            trialEndsAtUtc: DateTime.UtcNow.AddMinutes(-5),
            currentPeriodEndsAtUtc: null);

        // Re-login to refresh the session snapshot with expired trial state.
        circuit.Auth.Logout();
        Assert.True(circuit.Auth.Login("solo-recetas", "owner", "Secreta123"));
        owner = circuit.Auth.CurrentUser!;

        Assert.Throws<PlanAccessDeniedException>(() => circuit.Categories.Add(new ProductCategory { Name = "Bloqueada" }));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.Products.Add(new Product { Name = "Bloqueado", Price = 100m }));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.Suppliers.Add(new Supplier { Name = "Prov", Cuit = "30712345671", TaxCondition = TaxCondition.Monotributista }));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.Ingredients.Add(new Ingredient { Name = "Azúcar", Unit = "kg" }, owner));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.Recipes.Add(new Recipe { Name = "Torta", Yield = 1 }));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.Invoices.Add(new Invoice(), owner));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.StockCounts.Confirm(new StockCountRequest { Confirmed = true }, owner));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.BusinessSettings.SetTaxCondition(TaxCondition.ResponsableInscripto, owner));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.Users.Add(new User { Username = "nuevo", PasswordHash = "Secreta123", Role = UserRole.Cashier }));
        Assert.Throws<PlanAccessDeniedException>(() => circuit.DataReset.ResetAll(owner));

        // Existing data remained intact (DataReset and mutations did not execute).
        Assert.Single(circuit.Categories.GetAll());
        Assert.Equal(TaxCondition.Monotributista, circuit.BusinessSettings.TaxCondition);
    }

    [Fact]
    public async Task B5_UnauthenticatedWrites_ThrowWithoutMutatingSharedWorkspace()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var tenantUsers = new TenantUserService(factory, registry);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        // Test directly against TenantStorageAccessor WITHOUT PlanAccessService to prove storage layer itself is read-only.
        var auth = new AuthService(legacyStorage, sessionStore);
        var rawAccessor = new TenantStorageAccessor(auth, legacyStorage, registry, planAccess: null);
        var categories = new ProductCategoryService(rawAccessor);
        var sales = new SaleService(rawAccessor, new RecipeService(rawAccessor), new IngredientService(rawAccessor));
        var cash = new CashRegisterService(rawAccessor, sales);

        Assert.Throws<UnauthorizedAccessException>(() => categories.Add(new ProductCategory { Name = "Intrusa" }));
        Assert.Throws<UnauthorizedAccessException>(() => cash.Open(500m));

        // Subsequent reads from another unauthenticated caller see completely clean empty state.
        var auth2 = new AuthService(legacyStorage, sessionStore);
        var rawAccessor2 = new TenantStorageAccessor(auth2, legacyStorage, registry, planAccess: null);
        Assert.Empty(new ProductCategoryService(rawAccessor2).GetAll());
        Assert.Null(new CashRegisterService(rawAccessor2, sales).GetCurrent());
    }

    private sealed class SkipFirstSlugPrecheckInterceptor : DbCommandInterceptor
    {
        private int _skipped;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            // Simulate a TOCTOU race where the initial slug pre-check saw no row just before a concurrent signup committed.
            if (command.CommandText.Contains("EXISTS", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("\"Businesses\"", StringComparison.OrdinalIgnoreCase) &&
                Interlocked.CompareExchange(ref _skipped, 1, 0) == 0)
            {
                var table = new DataTable();
                table.Columns.Add("exists", typeof(bool));
                table.Rows.Add(false);
                return new ValueTask<InterceptionResult<DbDataReader>>(
                    InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task B6_DuplicateSlugRegistration_ReturnsBadRequestEvenUnderConcurrentRace()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var tenantUsers = new TenantUserService(factory, registry);
        var registration = new TenantRegistrationService(factory, registry);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);

        // Winner commits "parrilla-sur".
        await registration.RegisterBusinessAsync("Parrilla Sur", "parrilla-sur", "owner0", "Secreta123");

        // Second request simulates a TOCTOU race: pre-check misses, real SQLite unique index IX_Businesses_Slug
        // throws DbUpdateException on SaveChangesAsync, service rolls back and maps it to InvalidOperationException.
        var racingOptions = new DbContextOptionsBuilder<GastroDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new SkipFirstSlugPrecheckInterceptor())
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        var racingRegistration = new TenantRegistrationService(new SqliteDbContextFactory(racingOptions), registry);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            racingRegistration.RegisterBusinessAsync("Parrilla Sur", "parrilla-sur", "owner1", "Secreta123"));
        Assert.Contains("identificador", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Endpoint returns 400 BadRequest (never 500) on duplicate slug.
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        var dupReq = new AuthRegisterRequest("Otra Parrilla", "parrilla-sur", "otro", "Secreta123", "Otro", TaxCondition.Monotributista);
        var result = await AuthEndpoints.HandleRegisterAsync(ctx, dupReq, registration, sessionStore, CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task B8_ConcurrentStockCountAndSnapshotSaves_DoNotDeadlock_AndCanAccessPathGatesSettings()
    {
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"gastroapp-b8-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<GastroDbContext>()
                .UseSqlite($"DataSource={tempDbPath};Default Timeout=30")
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                .Options;

            IDbContextFactory<GastroDbContext> factory = new SqliteDbContextFactory(options);
            await using (var initDb = await factory.CreateDbContextAsync())
            {
                await initDb.Database.MigrateAsync();
                await initDb.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
            }

            var tenants = new TenantService(factory);
            var bridge = new PostgresWorkspaceBridge(factory);
            var registry = new TenantWorkspaceRegistry(bridge);
            var tenantUsers = new TenantUserService(factory, registry);
            var registration = new TenantRegistrationService(factory, registry);
            var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
            var legacyStorage = DataStorageService.CreatePostgresBacked();

            var reg = await registration.RegisterBusinessAsync("Cocina Activa", "cocina-activa", "owner", "Secreta123", "Dueño", TaxCondition.Monotributista);
            var circuitA = new FullTenantCircuit(legacyStorage, sessionStore, registry);
            var circuitB = new FullTenantCircuit(legacyStorage, sessionStore, registry);
            Assert.True(circuitA.Auth.Login("cocina-activa", "owner", "Secreta123"));
            Assert.True(circuitB.Auth.Login("cocina-activa", "owner", "Secreta123"));

            Assert.True(circuitA.PlanAccess.CanAccessPath("/settings/fiscal"));
            Assert.True(circuitA.PlanAccess.CanAccessPath("/settings/reset"));

            var owner = circuitA.Auth.CurrentUser!;
            var ingredient = new Ingredient { Name = "Harina", Unit = "kg", IsActive = true };
            circuitA.Ingredients.Add(ingredient, owner);

            // Hammer concurrent StockCountService.Confirm (acquires SyncRoot -> _syncLock) alongside ProductCategoryService.Add
            // (acquires SyncRoot -> _syncLock in PostgresWorkspaceBridge). Must finish quickly with zero AB-BA deadlock.
            var stockTask = Task.Run(() =>
            {
                for (var i = 0; i < 8; i++)
                {
                    var current = circuitA.Ingredients.GetById(ingredient.Id)!.CurrentStock;
                    circuitA.StockCounts.Confirm(new StockCountRequest
                    {
                        Confirmed = true,
                        Lines = new List<StockCountLineInput>
                        {
                            new()
                            {
                                IngredientId = ingredient.Id,
                                ExpectedStock = current,
                                CountedStock = current + 1m,
                                Reason = $"Conteo {i}"
                            }
                        }
                    }, owner);
                }
            });

            var saveTask = Task.Run(() =>
            {
                for (var i = 0; i < 8; i++)
                {
                    circuitB.Categories.Add(new ProductCategory { Name = $"Cat {i}" });
                }
            });

            var allTasks = Task.WhenAll(stockTask, saveTask);
            var completed = await Task.WhenAny(allTasks, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.Same(allTasks, completed);
            await allTasks;

            Assert.Equal(8m, circuitA.Ingredients.GetById(ingredient.Id)!.CurrentStock);
            Assert.Equal(8, circuitB.Categories.GetAll().Count);

            // Expired/suspended plan must gate settings/* through PlanAccessService.CanAccessPath as well.
            await tenants.UpdatePlanAsync(reg.Business.Id, PlanTier.Recetas, SubscriptionStatus.Suspended, null, null);
            circuitA.Auth.Logout();
            Assert.True(circuitA.Auth.Login("cocina-activa", "owner", "Secreta123"));
            Assert.False(circuitA.PlanAccess.CanAccessPath("/settings/fiscal"));
            Assert.False(circuitA.PlanAccess.CanAccessPath("/settings/reset"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var path = tempDbPath + suffix;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }

    private sealed class BlockingSingleThreadSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            // Deliberately simulates Blazor's RendererSynchronizationContext when blocked by sync-over-async:
            // callbacks cannot run until the caller unwinds, so any captured await deadlocks instead of completing.
        }
    }

    [Fact]
    public async Task LoadTenantWorkspace_AndAuthenticate_UnderBlazorSyncContext_NeverDeadlock()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var tenantUsers = new TenantUserService(factory, registry);
        var registration = new TenantRegistrationService(factory, registry);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);

        var reg = await registration.RegisterBusinessAsync("Café Sin Bloqueo", "cafe-sin-bloqueo", "lucia", "Secreta123");

        Exception? threadError = null;
        var done = new ManualResetEventSlim(false);
        var blazorLikeThread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new BlockingSingleThreadSyncContext());
            try
            {
                var workspace = registry.GetOrLoadWorkspace(reg.Business.Id, reg.MainBranch.Id);
                Assert.Single(workspace.Users);

                var issued = sessionStore.Authenticate("cafe-sin-bloqueo", "lucia", "Secreta123");
                Assert.NotNull(issued);
                Assert.Equal(reg.Business.Id, issued!.User.BusinessId);
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
            finally
            {
                done.Set();
            }
        })
        { IsBackground = true };

        blazorLikeThread.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(5)), "Sync-over-async deadlocked under single-threaded SynchronizationContext.");
        Assert.Null(threadError);
    }

    [Fact]
    public async Task AuthenticateAsync_WithBlankSlug_ResolvesUniqueUsername_AndFallsBackToPrincipalWhenAmbiguous()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var tenantUsers = new TenantUserService(factory, registry);
        var registration = new TenantRegistrationService(factory, registry);

        var principal = await tenants.EnsureDefaultBusinessAsync();
        await tenantUsers.EnsureDefaultOwnerAsync(principal.Id);

        var uniqueBiz = await registration.RegisterBusinessAsync("Café Único", "cafe-unico", "sofia_unica", "Secreta123");
        var sharedNameBiz = await registration.RegisterBusinessAsync("Otro Local", "otro-local", "admin", "OtraClave123");

        // Unique username without business slug resolves directly to the user's business.
        var resolvedUnique = await tenantUsers.AuthenticateAsync(null, "sofia_unica", "Secreta123");
        Assert.NotNull(resolvedUnique);
        Assert.Equal(uniqueBiz.Business.Id, resolvedUnique!.BusinessId);

        // Ambiguous username ("admin") without business slug falls back to "principal".
        var resolvedDefault = await tenantUsers.AuthenticateAsync(null, "admin", "admin");
        Assert.NotNull(resolvedDefault);
        Assert.Equal(principal.Id, resolvedDefault!.BusinessId);

        // Explicit business slug still authenticates the second tenant's "admin".
        var resolvedExplicit = await tenantUsers.AuthenticateAsync("otro-local", "admin", "OtraClave123");
        Assert.NotNull(resolvedExplicit);
        Assert.Equal(sharedNameBiz.Business.Id, resolvedExplicit!.BusinessId);

        // Display name with spaces/accents/uppercase also resolves via normalized slug ("Café Único" -> "cafe-unico").
        var resolvedByDisplayName = await tenantUsers.AuthenticateAsync("Café Único", "sofia_unica", "Secreta123");
        Assert.NotNull(resolvedByDisplayName);
        Assert.Equal(uniqueBiz.Business.Id, resolvedByDisplayName!.BusinessId);
    }
}
