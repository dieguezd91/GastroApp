namespace GastroApp.Services;

/// <summary>Resolves the active tenant workspace for the current Blazor circuit.</summary>
public interface ITenantStorageAccessor
{
    DataStorageService GetCurrent();
}
