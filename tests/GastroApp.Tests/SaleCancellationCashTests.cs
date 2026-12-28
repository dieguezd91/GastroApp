using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

/// <summary>Voiding a sale takes its cash out of the register open now, and only its cash.</summary>
public class SaleCancellationCashTests
{
    private readonly DataStorageService _storage = DataStorageService.CreatePostgresBacked();
    private readonly User _actor;
    private readonly Product _product;
    private readonly Ingredient _ingredient;
    private readonly Terminal _terminal;

    public SaleCancellationCashTests()
    {
        _actor = new User { Id = _storage.GetNextUserId(), Username = "duenio", PasswordHash = "hash", Role = UserRole.Owner, IsActive = true };
        _storage.Users.Add(_actor);
        (_product, _ingredient) = Terminal.AddProductWithRecipe(_storage, 10m);
        _terminal = Terminal.Create(_storage);
    }

    private int CurrentRegisterId => _storage.CurrentCashRegister!.Id;

    private Sale Sell(params (PaymentMethod Method, decimal Amount)[] payments)
    {
        var sale = Terminal.NewCashSale(_product);
        if (payments.Length > 0)
        {
            sale.Payments = payments.Select(p => new SalePayment
            {
                PaymentMethod = p.Method, Amount = p.Amount, ReceivedAmount = p.Method == PaymentMethod.Cash ? p.Amount : null
            }).ToList();
        }
        _terminal.Sales.Add(sale, _actor);
        return sale;
    }

    private void AssertUnchanged(Sale sale, decimal stock, int movements)
    {
        Assert.Equal(SaleStatus.Completed, sale.Status);
        Assert.Null(sale.CancelledAt);
        Assert.Equal(stock, _ingredient.CurrentStock);
        Assert.Equal(movements, _storage.CashMovements.Count);
    }

    [Fact]
    public void CashSale_LeavesTheDrawerAsBeforeTheSale()
    {
        _storage.OpenCashRegister(500m);
        var sale = Sell();

        _terminal.Sales.Cancel(sale.Id, " Error ", _actor);

        Assert.Equal(500m, _storage.GetExpectedCash(CurrentRegisterId));
        Assert.Equal(10m, _ingredient.CurrentStock);
        var movement = _storage.CashMovements.Last();
        Assert.Equal(CashMovementType.SaleCancellation, movement.Type);
        Assert.Equal((100m, sale.Id, _actor.Id, "Error"), (movement.Amount, movement.SaleId!.Value, movement.UserId!.Value, movement.Reason!));
    }

    [Fact]
    public void MixedSale_ReturnsOnlyItsCashPart()
    {
        _storage.OpenCashRegister(0m);
        var sale = Sell((PaymentMethod.Cash, 30m), (PaymentMethod.MercadoPago, 70m));

        _terminal.Sales.Cancel(sale.Id, "Error", _actor);

        Assert.Equal(0m, _storage.GetExpectedCash(CurrentRegisterId));
        var summary = _terminal.Cash.GetCurrentPaymentSummary();
        Assert.Equal(100m, summary.RegisteredTotal);
        Assert.Equal(30m, summary.RefundedTotal);
        Assert.Equal(0m, summary.Rows.Single(r => r.Method == PaymentMethod.Cash).NetAmount);
        Assert.Equal(70m, summary.Rows.Single(r => r.Method == PaymentMethod.MercadoPago).NetAmount);
    }

    [Fact]
    public void NonCashSale_CanBeCancelledWithoutAnOpenRegister()
    {
        _storage.OpenCashRegister(0m);
        var sale = Sell((PaymentMethod.MercadoPago, 100m));
        _storage.CurrentCashRegister!.IsOpen = false;

        _terminal.Sales.Cancel(sale.Id, "Error", _actor);

        Assert.Equal(SaleStatus.Cancelled, sale.Status);
        Assert.Empty(_storage.CashMovements);
    }

    [Fact]
    public void CashSale_WithoutAnOpenRegister_IsRejectedBeforeAnyChange()
    {
        _storage.OpenCashRegister(0m);
        var sale = Sell();
        _storage.CurrentCashRegister!.IsOpen = false;

        var error = Assert.Throws<InvalidOperationException>(() => _terminal.Sales.Cancel(sale.Id, "Error", _actor));

        Assert.Equal("Debe haber una caja abierta para anular una venta cobrada en efectivo.", error.Message);
        AssertUnchanged(sale, stock: 9m, movements: 1);
    }

    [Fact]
    public void CashSale_AboveTheDrawer_IsRejectedBeforeAnyChange()
    {
        _storage.OpenCashRegister(0m);
        var sale = Sell();
        _terminal.Cash.AddManualMovement(CashMovementType.Withdrawal, 1m, "Retiro", _actor);

        var error = Assert.Throws<InvalidOperationException>(() => _terminal.Sales.Cancel(sale.Id, "Error", _actor));

        Assert.Equal("El monto supera el efectivo disponible en caja.", error.Message);
        AssertUnchanged(sale, stock: 9m, movements: 2);
    }

    [Fact]
    public void SaleFromAClosedRegister_IsPaidByTheOpenOne()
    {
        _storage.OpenCashRegister(0m);
        var sale = Sell();
        var closed = _storage.CurrentCashRegister!;
        closed.IsOpen = false;
        _storage.OpenCashRegister(400m);

        _terminal.Sales.Cancel(sale.Id, "Error", _actor);

        Assert.NotEqual(closed.Id, CurrentRegisterId);
        Assert.Equal(100m, _storage.GetExpectedCash(closed.Id));
        Assert.Equal(300m, _storage.GetExpectedCash(CurrentRegisterId));
        Assert.Equal(closed.Id, sale.CashRegisterId);
    }

    [PostgresFact]
    public async Task CancellationMovement_SurvivesAReload()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var storage = await database.InitializeAsync();
        var (product, _) = Terminal.AddProductWithRecipe(storage, 10m);
        var actor = storage.Users.Single();
        storage.OpenCashRegister(0m);
        var terminal = Terminal.Create(storage);
        var sale = Terminal.NewCashSale(product);
        terminal.Sales.Add(sale, actor);

        terminal.Sales.Cancel(sale.Id, "Error", actor);

        var reloaded = database.Reload();
        Assert.Equal(0m, reloaded.GetExpectedCash(reloaded.CurrentCashRegister!.Id));
        Assert.Equal(CashMovementType.SaleCancellation, reloaded.CashMovements.Last().Type);
        Assert.Equal(SaleStatus.Cancelled, reloaded.Sales.Single().Status);
    }
}
