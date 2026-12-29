namespace GastroApp.Models;

/// <summary>What anyone with its address can read: no costs, stock figures or identifiers.</summary>
public sealed record PublicMenu(string Name, string Address, string Phone, IReadOnlyList<PublicMenuSection> Sections);

public sealed record PublicMenuSection(string Name, IReadOnlyList<PublicMenuItem> Items);

public sealed record PublicMenuItem(string Name, string? Description, decimal Price, bool IsAvailable, IReadOnlyList<PublicMenuOptions> Options);

public sealed record PublicMenuOptions(string Name, IReadOnlyList<(string Name, decimal PriceDelta)> Items);
