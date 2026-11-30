using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Resolves the active tenant workspace and enforces active plan/module access for the current Blazor circuit.</summary>
public interface ITenantStorageAccessor
{
    DataStorageService GetCurrent();

    void RequireModuleAccess(AppModule? requiredModule = null);
}
