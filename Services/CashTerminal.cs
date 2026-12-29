using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>
/// The collection point this device charges at. Scoped to the circuit; the browser keeps the choice in a cookie, so it
/// survives reloads and operator changes. Without a valid choice the first point of the business is used.
/// </summary>
public sealed class CashTerminal
{
    public const string CookieName = "mandil_cash_point";

    private string? _chosen;

    public event Action? Changed;

    public string PointIn(DataStorageService storage)
    {
        var points = PointsOf(storage);
        return points.FirstOrDefault(p => BusinessOperationalSettings.SameCashPoint(p, _chosen)) ?? points[0];
    }

    /// <summary>The session in progress at this point, or its last closed one.</summary>
    public CashRegister? RegisterIn(DataStorageService storage) => storage.RegisterAt(PointIn(storage));

    public CashRegister? OpenRegisterIn(DataStorageService storage) =>
        RegisterIn(storage) is { IsOpen: true } register ? register : null;

    /// <summary>Applies the choice the browser sent with the page; a circuit has no reliable request to read it from.</summary>
    internal void Restore(string? point) => _chosen ??= point;

    internal void Choose(string point)
    {
        _chosen = point;
        Changed?.Invoke();
    }

    internal static IReadOnlyList<string> PointsOf(DataStorageService storage) =>
        storage.BusinessSettings.Operational?.CashPoints is { Count: > 0 } points
            ? points
            : [CashRegister.DefaultPointName];
}
