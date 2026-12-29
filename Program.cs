using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using GastroApp.Data;
using GastroApp.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor();
builder.Services.AddHttpContextAccessor();

// Servicios de dominio (Scoped por circuito/tenant vía ITenantStorageAccessor) y persistencia PostgreSQL/JSON
builder.Services.AddGastroDomainServices();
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
app.MapBillingEndpoints();
if (usingPostgres)
{
    app.MapOrderEndpoints();
}
app.MapBlazorHub();
app.MapFallbackToPage("/_Host");

app.Run();
