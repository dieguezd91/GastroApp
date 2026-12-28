using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

public class UserService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private DataStorageService _storage => _getStorage();

    public UserService(DataStorageService storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
    }

    [ActivatorUtilitiesConstructor]
    public UserService(ITenantStorageAccessor storageAccessor)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
    }

    public List<User> GetAll()
    {
        using var workspace = _storage.EnterScope();
        return _storage.Users.ToList();
    }

    public User? GetById(int id)
    {
        using var workspace = _storage.EnterScope();
        return _storage.Users.FirstOrDefault(u => u.Id == id);
    }

    public User? GetByUsername(string username)
    {
        using var workspace = _storage.EnterScope();
        return _storage.Users.FirstOrDefault(u => u.Username == username);
    }

    public void Add(User user)
    {
        _storageAccessor?.RequireModuleAccess();
        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(user.PasswordHash);
        using var workspace = _storage.EnterScope();
        user.Id = _storage.GetNextUserId();
        _storage.Users.Add(user);
        _storage.SaveToFile();
    }

    public void Update(User user)
    {
        _storageAccessor?.RequireModuleAccess();
        var newHash = string.IsNullOrEmpty(user.PasswordHash) ? null : BCrypt.Net.BCrypt.HashPassword(user.PasswordHash);
        using var workspace = _storage.EnterScope();
        var existing = GetById(user.Id);
        if (existing != null)
        {
            existing.Username = user.Username;
            existing.PasswordHash = newHash ?? existing.PasswordHash;
            existing.Role = user.Role;
            _storage.SaveToFile();
        }
    }

    public void Delete(int id)
    {
        _storageAccessor?.RequireModuleAccess();
        using var workspace = _storage.EnterScope();
        var user = GetById(id);
        if (user != null)
        {
            _storage.Users.Remove(user);
            _storage.SaveToFile();
        }
    }
}
