using System.Globalization;
using System.IO.Compression;
using System.Text;
using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Shared.Catalog;
using GastroApp.Shared.Pos;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Copies to go back after a mistake, and the data of the business in spreadsheets.</summary>
public class BackupService(ITenantStorageAccessor storageAccessor, PostgresWorkspaceBridge bridge, IDbContextFactory<GastroDbContext> database,
    AuthService? auth = null, DemoModeService? demo = null)
{
    public IReadOnlyList<BackupInfo> GetAll(User? actor) => bridge.GetBackups(RequireActor(actor).User.BusinessId);

    public void Create(User? actor)
    {
        RequireOwnBusiness();
        var (_, user) = RequireActor(actor);
        bridge.CreateBackup(user.BusinessId, user.Username);
    }

    /// <summary>Everything goes back to how it was, and how it is now is stored as another copy.</summary>
    public void Restore(int backupId, User? actor)
    {
        RequireOwnBusiness();
        RequireActor(actor).Storage.RestoreBackup(backupId, actor);
    }

    /// <summary>A compressed file with one spreadsheet of each kind of record.</summary>
    public async Task<byte[]> ExportAsync(User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var (storage, user) = RequireActor(actor);
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        var customers = await db.Customers.AsNoTracking().Where(c => c.BusinessId == user.BusinessId).OrderBy(c => c.Name).ToListAsync(cancellationToken);
        var expenses = await db.Expenses.AsNoTracking().Where(e => e.BusinessId == user.BusinessId && e.BranchId == branchId && e.RemovedAtUtc == null)
            .OrderBy(e => e.Day).ThenBy(e => e.Id).ToListAsync(cancellationToken);

        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var workspace = storage.EnterScope();
            var categories = storage.ProductCategories.ToDictionary(c => c.Id, c => c.Name);
            var recipes = storage.Recipes.ToDictionary(r => r.Id, r => r.Name);
            var suppliers = storage.Suppliers.ToDictionary(s => s.Id, s => s.Name);
            var ingredients = storage.Ingredients.ToDictionary(i => i.Id, i => i.Name);

            Add(zip, "productos", "Producto;Categoria;Precio;Costo;Receta;Activo;IVA;Descripcion;Precio retiro y envio;Se vende en", storage.Products.Select(p => new object?[]
                { p.Name, p.CategoryId is int c ? categories.GetValueOrDefault(c) : null, p.Price, p.Cost, p.RecipeId is int r ? recipes.GetValueOrDefault(r) : null, p.IsActive, p.VatRate, p.Description, p.TakeawayPrice, CatalogFormat.Place(p.SoldIn) }));
            Add(zip, "ingredientes", "Ingrediente;Unidad;Stock;Stock minimo;Activo", storage.Ingredients.Select(i => new object?[] { i.Name, i.Unit, i.CurrentStock, i.MinStock, i.IsActive }));
            Add(zip, "recetas", "Receta;Rinde;Componente;Cantidad;Unidad;Merma %", storage.Recipes.SelectMany(r =>
                r.Ingredients.Select(i => new object?[] { r.Name, r.Yield, ingredients.GetValueOrDefault(i.IngredientId, i.IngredientName), i.Quantity, i.Unit, i.WastePercent })
                    .Concat(r.SubRecipes.Select(x => new object?[] { r.Name, r.Yield, recipes.GetValueOrDefault(x.SubRecipeId), x.Quantity, "receta", x.WastePercent }))));
            Add(zip, "proveedores", "Proveedor;CUIT", storage.Suppliers.Select(s => new object?[] { s.Name, s.Cuit }));
            Add(zip, "compras", "Fecha;Factura;Proveedor;Ingrediente;Cantidad;Unidad;Precio;IVA;Anulada", storage.Invoices.SelectMany(i => i.Items.Select(x => new object?[]
                { i.Date, i.InvoiceNumber, suppliers.GetValueOrDefault(i.SupplierId), x.IngredientName, x.Quantity, x.Unit, x.UnitPrice, x.VatRate, i.Status == InvoiceStatus.Cancelled })));
            Add(zip, "ventas", "Venta;Fecha;Canal;Empleado;Total;Descuento;Estado;Motivo de anulacion;Caja", storage.Sales.Select(s => new object?[]
                { s.Id, s.Date, ManagementReportService.ChannelName(s.Channel), s.CreatedByUsername, s.Total, s.Items.Sum(i => i.GrossSubtotal) - s.Total,
                    s.Status == SaleStatus.Cancelled ? "Anulada" : "Cobrada", s.CancellationReason, s.CashRegisterId }));
            Add(zip, "ventas-productos", "Venta;Fecha;Producto;Opciones;Cantidad;Precio;Subtotal;Costo unitario", storage.Sales.SelectMany(s => s.Items.Select(i => new object?[]
                { s.Id, s.Date, i.ProductName, i.SelectedOptionsSummary, i.Quantity, i.Price, i.Subtotal, i.UnitCost })));
            Add(zip, "ventas-pagos", "Venta;Fecha;Medio;Importe;Propina", storage.Sales.SelectMany(s => s.Payments.Select(p => new object?[]
                { s.Id, s.Date, PosFormat.PaymentLabel(p.PaymentMethod), p.Amount, p.TipAmount })));
            // The ones a sale took are also among its payments.
            Add(zip, "pagos-a-cuenta", "Cuenta;Fecha;Medio;Importe;Propina;Estado;Venta;Caja;Usuario", storage.AccountPayments.Select(p => new object?[]
                { p.AccountId, p.Date, PosFormat.PaymentLabel(p.PaymentMethod), p.Amount, p.TipAmount,
                    p.VoidedAt != null ? "Anulado" : p.IsPending ? "Pendiente" : "Incluido en la venta", p.SaleId, p.CashRegisterId, p.Username }));
            Add(zip, "devoluciones", "Devolucion;Venta;Fecha;Empleado;Motivo;Total", storage.SaleRefunds.Select(r => new object?[] { r.Id, r.SaleId, r.Date, r.Username, r.Reason, r.Total }));
            Add(zip, "cajas", "Caja;Punto;Apertura;Cierre;Inicial;Esperado;Contado;Diferencia", storage.CashRegisters.Select(r => new object?[]
                { r.Id, r.PointName, r.OpenDate, r.CloseDate, r.InitialAmount, r.IsOpen ? null : r.ExpectedAmount, r.IsOpen ? null : r.FinalAmount, r.IsOpen ? null : r.Difference }));
            Add(zip, "caja-movimientos", "Fecha;Caja;Entra;Sale;Venta;Usuario;Motivo", storage.CashMovements.Select(m => new object?[]
                { m.Date, m.CashRegisterId, m.Type.IsInflow() ? m.Amount : null, m.Type.IsInflow() ? null : m.Amount, m.SaleId, m.Username, m.Reason }));
            Add(zip, "stock-movimientos", "Fecha;Ingrediente;Tipo;Cantidad;Unidad;Stock resultante;Usuario;Motivo", storage.StockMovements.Select(m => new object?[]
                { m.Date, ingredients.GetValueOrDefault(m.IngredientId), StockMovementLabels.GetLabel(m.Type), m.Quantity, m.Unit, m.ResultingStock, m.Username, m.Reason }));
            Add(zip, "comprobantes-arca", "Venta;Tipo;Punto de venta;Numero;CAE;Cliente;Documento;Neto;IVA;Total;Autorizado", storage.FiscalDocuments.Where(d => d.Status == FiscalDocumentStatus.Authorized).Select(d => new object?[]
                { d.SaleId, ArcaProtocol.VoucherLabel(d.VoucherType), d.PointOfSale, d.VoucherNumber, d.Cae, d.CustomerName, d.CustomerDocNumber, d.NetAmount, d.VatAmount, d.TotalAmount,
                    d.AuthorizedAtUtc is { } at ? BusinessClock.FromUtc(at) : null }));
            Add(zip, "clientes", "Cliente;Telefono;Direccion;Indicaciones;Zona;Ultimo pedido", customers.Select(c => new object?[] { c.Name, c.Phone, c.Address, c.AddressNotes, c.Zone, BusinessClock.FromUtc(c.LastOrderAtUtc) }));
            Add(zip, "gastos", "Fecha;Categoria;Detalle;Importe;Usuario", expenses.Select(e => new object?[] { e.Day, e.Category, e.Description, e.Amount, e.Username }));
        }
        return output.ToArray();
    }

    private static void Add(ZipArchive zip, string name, string header, IEnumerable<object?[]> rows)
    {
        // The mark lets the spreadsheet read the accents.
        using var file = new StreamWriter(zip.CreateEntry($"{name}.csv", CompressionLevel.Optimal).Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        file.Write(header + "\r\n");
        foreach (var row in rows) file.Write(string.Join(';', row.Select(Text)) + "\r\n");
    }

    private static string Text(object? value) => value switch
    {
        null => string.Empty,
        bool yes => yes ? "Si" : "No",
        decimal number => number.ToString("0.####", PosFormat.ArgentineNumbers),
        DateTime moment => moment.ToString("dd'/'MM'/'yyyy HH':'mm", CultureInfo.InvariantCulture),
        DateOnly day => day.ToString("dd'/'MM'/'yyyy", CultureInfo.InvariantCulture),
        string text => ManagementReportService.CsvText(text),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private (DataStorageService Storage, User User) RequireActor(User? actor)
    {
        storageAccessor.RequireModuleAccess();
        var storage = storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        return (storage, storage.RequireLiveAdmin(actor));
    }

    private void RequireOwnBusiness()
    {
        if (demo?.IsDemoBusiness(auth?.CurrentBusiness) == true)
            throw new InvalidOperationException("La demostración no guarda copias: se restaura sola.");
    }
}
