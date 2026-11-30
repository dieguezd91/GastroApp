using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

// Entry point of the admin "Reiniciar datos" screen. The reset itself lives in DataStorageService because it
// replaces collections with private setters and the data file; see Docs/Architecture/DataReset.md.
public class DataResetService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private DataStorageService _storage => _getStorage();

    public DataResetService(DataStorageService storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
    }

    [ActivatorUtilitiesConstructor]
    public DataResetService(ITenantStorageAccessor storageAccessor)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
    }

    // Revalidates that the actor is a live admin, backs up data.json and empties everything except that admin.
    // Returns the backup file name. Throws UnauthorizedAccessException (not an admin) or
    // InvalidOperationException (backup or save failed); in both cases nothing changed.
    public string ResetAll(User? actor)
    {
        _storageAccessor?.RequireModuleAccess();
        return _storage.ResetAll(actor);
    }
}
