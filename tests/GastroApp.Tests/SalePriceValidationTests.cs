using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

/// <summary>A sale is only stored at the current catalog prices, options included.</summary>
public class SalePriceValidationTests
{
    private readonly DataStorageService _storage = DataStorageService.CreatePostgresBacked();
    private readonly User _actor;
    private readonly Product _product;
    private readonly SaleService _sales;

    public SalePriceValidationTests()
    {
        _actor = new User { Id = _storage.GetNextUserId(), Username = "duenio", PasswordHash = "hash", Role = UserRole.Owner, IsActive = true };
        _storage.Users.Add(_actor);
        (_product, _) = Terminal.AddProductWithRecipe(_storage, 10m);
        _storage.OpenCashRegister(0m);
        _sales = Terminal.Create(_storage).Sales;
    }

    // Names chosen to look like the separators of the summary.
    private void AddOptions() => _product.OptionGroups =
    [
        new ProductOptionGroup
        {
            Name = "Tamaño", IsRequired = true, SortOrder = 1,
            Options = [new() { Name = "Chico" }, new() { Name = "Chico, frío", PriceDelta = -10m }, new() { Name = "Grande (doble)", PriceDelta = 50m }]
        },
        new ProductOptionGroup
        {
            Name = "Extra: dulce", AllowMultiple = true, MaxSelections = 2, SortOrder = 2,
            Options = [new() { Name = "Miel", PriceDelta = 1500.5m }, new() { Name = "Azúcar" }]
        }
    ];

    private SaleItem Line(params (int Group, int[] Options)[] chosen)
    {
        var (price, summary) = ProductOptionRules.ValidateAndPriceSelection(_product, chosen
            .Select(c => (_product.OptionGroups[c.Group],
                (IReadOnlyList<ProductOptionItem>)c.Options.Select(o => _product.OptionGroups[c.Group].Options[o]).ToList())).ToList());
        return new SaleItem { ProductId = _product.Id, ProductName = _product.Name, Price = price, Quantity = 1, SelectedOptionsSummary = summary.Length == 0 ? null : summary };
    }

    private static Sale SaleOf(SaleItem line)
    {
        var sale = new Sale { ClientOperationId = Guid.NewGuid(), Items = [line] };
        sale.Payments = [new SalePayment { PaymentMethod = PaymentMethod.MercadoPago, Amount = sale.Total }];
        return sale;
    }

    [Fact]
    public void EverySelection_IsRecognizedFromItsSummary()
    {
        AddOptions();
        (int, int[])[][] selections =
        [
            [(0, [0])], [(0, [1])], [(0, [2])],
            [(0, [0]), (1, [0])], [(0, [1]), (1, [1])], [(0, [2]), (1, [0, 1])]
        ];

        foreach (var selection in selections)
        {
            var line = Line(selection);
            Assert.True(ProductOptionRules.TryPriceSummary(_product, line.SelectedOptionsSummary, out var price, out var summary), line.SelectedOptionsSummary);
            Assert.Equal((line.Price, line.SelectedOptionsSummary), (price, summary));
        }
    }

    [Fact]
    public void ASkippedOptionalGroup_DoesNotHideTheNextOne()
    {
        AddOptions();
        _product.OptionGroups[0].IsRequired = false;
        var line = Line((1, [0]));

        Assert.True(ProductOptionRules.TryPriceSummary(_product, line.SelectedOptionsSummary, out var price, out _));
        Assert.Equal(1600.5m, price);
    }

    [Fact]
    public void ACommaInAnOptionName_IsNeverReadAsTwoOptions()
    {
        ProductOptionGroup Group(bool multiple) => new()
        {
            Name = "Salsa", AllowMultiple = multiple, MaxSelections = 0,
            Options = [new() { Name = "Ajo" }, new() { Name = "Limón" }, new() { Name = "Ajo, Limón", PriceDelta = 7m }]
        };
        _product.OptionGroups = [Group(multiple: false)];
        ProductOptionRules.ValidateOptionGroups(_product.Price, _product.OptionGroups);

        Assert.True(ProductOptionRules.TryPriceSummary(_product, Line((0, [2])).SelectedOptionsSummary, out var price, out _));

        Assert.Equal(107m, price);
        Assert.Throws<InvalidOperationException>(() => ProductOptionRules.ValidateOptionGroups(100m, [Group(multiple: true)]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public void APriceOtherThanTheCatalogOne_IsRejectedWithNothingStored(decimal price)
    {
        var sale = SaleOf(new SaleItem { ProductId = _product.Id, ProductName = _product.Name, Price = price, Quantity = 1 });

        Assert.Throws<SalePriceChangedException>(() => _sales.Add(sale, _actor));

        Assert.Empty(_storage.Sales);
        Assert.Empty(_storage.StockMovements);
    }

    [Fact]
    public void AnOldCart_IsRejected_ThenUpdatedAndSold()
    {
        AddOptions();
        var cart = SaleOf(Line((0, [2]), (1, [0])));
        _product.Price = 200m;
        _product.OptionGroups[0].Options[2].PriceDelta = 80m;
        Assert.Throws<SalePriceChangedException>(() => _sales.Add(cart, _actor));

        var change = Assert.Single(_sales.UpdateCartPrices(cart, Guid.NewGuid()));

        Assert.Equal((1650.5m, 1780.5m), (change.OldPrice, change.NewPrice!.Value));
        Assert.Contains("Grande (doble) (+$ 80)", cart.Items[0].SelectedOptionsSummary);
        Assert.Empty(_sales.UpdateCartPrices(cart, Guid.NewGuid()));
        _sales.Add(SaleOf(cart.Items[0]), _actor);
        Assert.Equal(1780.5m, Assert.Single(_storage.Sales).Total);
    }

    [Fact]
    public void ARemovedOrMissingOption_CannotBeSold()
    {
        AddOptions();
        var line = Line((0, [2]));
        _product.OptionGroups[0].Options[2].IsActive = false;
        var withoutRequired = new SaleItem { ProductId = _product.Id, ProductName = _product.Name, Price = _product.Price, Quantity = 1 };

        foreach (var item in new[] { line, withoutRequired })
        {
            var change = Assert.Single(_sales.UpdateCartPrices(SaleOf(item), Guid.NewGuid()));
            Assert.Null(change.NewPrice);
            Assert.Throws<SalePriceChangedException>(() => _sales.Add(SaleOf(item), _actor));
        }
    }

    [Fact]
    public void ARegisteredSale_CanBeRetriedAfterAPriceChange()
    {
        Sale Attempt(Guid id)
        {
            var sale = Terminal.NewCashSale(_product);
            sale.ClientOperationId = id;
            sale.Items[0].Price = 100m;
            sale.Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 100m, ReceivedAmount = 100m }];
            return sale;
        }
        var id = Guid.NewGuid();
        _sales.Add(Attempt(id), _actor);
        _product.Price = 300m;

        Assert.Empty(_sales.UpdateCartPrices(Attempt(id), id));
        _sales.Add(Attempt(id), _actor);

        Assert.Single(_storage.Sales);
    }
}
