namespace GastroApp.Models;

/// <summary>A collection point as seen from one device.</summary>
public sealed record CashPointStatus(string Name, int? OpenRegisterId, bool IsSelected);
