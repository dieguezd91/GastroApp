using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using GastroApp.Data;
using GastroApp.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor();
builder.Services.AddHttpContextAccessor();

// Almacenamiento base local y servicios de dominio (aislados por circuito/tenant mediante ITenantStorageAccessor)
builder.Services.AddSingleton<DataStorageService>();
builder.Services.AddScoped<ProductService>();
builder.Services.AddScoped<ProductCategoryService>();
builder.Services.AddScoped<SaleService>(sp =>
{
    var saleService = new SaleService(sp.GetRequiredService<DataStorageService>());
    saleService.SetRecipeService(sp.GetRequiredService<RecipeService>());
    saleService.SetIngredientService(sp.GetRequiredService<IngredientService>());
    return saleService;
});
builder.Services.AddSingleton<CashRegisterService>();
builder.Services.AddSingleton<SaleHistoryService>();
builder.Services.AddSingleton<UserService>();
// Authentication and plan access belong to the Blazor circuit, not the shared business state.
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<PlanAccessService>();

// Servicios de catálogo, ingredientes, recetas y compras (Scoped al tenant activo)
builder.Services.AddScoped<SupplierService>();
builder.Services.AddScoped<InvoiceService>();
builder.Services.AddScoped<IngredientService>();
builder.Services.AddScoped<StockCountService>();
builder.Services.AddScoped<RecipeService>();
builder.Services.AddSingleton<BusinessSettingsService>();
builder.Services.AddSingleton<DataResetService>();
builder.Services.AddGastroPersistence(builder.Configuration);

var app = builder.Build();

// Cargar datos persistidos al iniciar (PostgreSQL cuando está configurado; data.json como respaldo local)
var storage = app.Services.GetRequiredService<DataStorageService>();
var usingPostgres = await DatabaseInitializer.InitializeIfConfiguredAsync(
    app.Services,
    app.Configuration,
    app.Logger,
    storage);
if (!usingPostgres)
{
    storage.LoadFromFile();
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();

app.UseStaticFiles();

app.UseRouting();

app.MapAuthEndpoints();
app.MapBlazorHub();
app.MapFallbackToPage("/_Host");

app.Run();
