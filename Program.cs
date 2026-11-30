using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using GastroApp.Data;
using GastroApp.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor();
builder.Services.AddHttpContextAccessor();

// Servicios de la app (Singleton para mantener estado en memoria)
builder.Services.AddSingleton<DataStorageService>();
builder.Services.AddSingleton<ProductService>();
builder.Services.AddSingleton<ProductCategoryService>();
builder.Services.AddSingleton<SaleService>();
builder.Services.AddSingleton<CashRegisterService>();
builder.Services.AddSingleton<SaleHistoryService>();
builder.Services.AddSingleton<UserService>();
// Authentication and plan access belong to the Blazor circuit, not the shared business state.
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<PlanAccessService>();

// Nuevos servicios para gestión de ingredientes y recetas
builder.Services.AddSingleton<SupplierService>();
builder.Services.AddSingleton<InvoiceService>();
builder.Services.AddSingleton<IngredientService>();
builder.Services.AddSingleton<StockCountService>();
builder.Services.AddSingleton<RecipeService>();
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

// Configurar dependencias entre servicios (para evitar ciclos en DI)
var invoiceService = app.Services.GetRequiredService<InvoiceService>();
var ingredientService = app.Services.GetRequiredService<IngredientService>();
var saleService = app.Services.GetRequiredService<SaleService>();
var recipeService = app.Services.GetRequiredService<RecipeService>();

invoiceService.SetIngredientService(ingredientService);
invoiceService.SetRecipeService(recipeService);
saleService.SetRecipeService(recipeService);
saleService.SetIngredientService(ingredientService);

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
