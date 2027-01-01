using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Shared.Takeaway;

/// <summary>Products chosen on the screen that were not sent yet.</summary>
public sealed class OrderDraft
{
    private readonly List<OrderDraftLine> lines = [];

    public IReadOnlyList<OrderDraftLine> Lines => lines;
    public decimal Total => lines.Sum(l => l.Price * l.Quantity);

    public int QuantityOf(Product product) => lines.Where(l => l.Product.Id == product.Id).Sum(l => l.Quantity);

    public void Add(Product product, decimal price, string? summary, IReadOnlyList<OrderOptionRequest>? options)
    {
        summary = string.IsNullOrWhiteSpace(summary) ? null : summary;
        if (lines.FirstOrDefault(l => l.Product.Id == product.Id && l.Summary == summary && string.IsNullOrWhiteSpace(l.Notes)) is { } line) Change(line, 1);
        else lines.Add(new OrderDraftLine { Product = product, Price = price, Summary = summary, Options = options });
    }

    public void Change(OrderDraftLine line, int change)
    {
        line.Quantity = Math.Min(OrderService.MaxQuantity, line.Quantity + change);
        if (line.Quantity <= 0) lines.Remove(line);
    }

    public IReadOnlyList<OrderLineRequest> ToRequest() =>
        lines.Select(l => new OrderLineRequest(l.Product.Id, l.Quantity, l.Notes, l.Options)).ToList();
}

public sealed class OrderDraftLine
{
    public required Product Product { get; init; }
    public required decimal Price { get; init; }
    public string? Summary { get; init; }
    public IReadOnlyList<OrderOptionRequest>? Options { get; init; }
    public int Quantity { get; set; } = 1;
    public string? Notes { get; set; }
}
