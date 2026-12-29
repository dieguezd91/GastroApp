using System.Collections.Concurrent;

namespace GastroApp.Services;

/// <summary>
/// Process-wide cache of isolated tenant workspaces in PostgreSQL mode, backed by globally unique
/// ID counters so concurrent tenants never collide on primary keys or leak in-memory state.
/// </summary>
public class TenantWorkspaceRegistry
{
    private readonly PostgresWorkspaceBridge _bridge;
    private readonly ConcurrentDictionary<(int BusinessId, int BranchId), DataStorageService> _workspaces = new();
    private readonly ConcurrentDictionary<(int BusinessId, int BranchId), object> _loadLocks = new();
    private readonly ConcurrentDictionary<(int BusinessId, int? RequestedBranchId), int> _resolvedBranches = new();
    private readonly ConcurrentDictionary<string, int> _globalMaxIds = new(StringComparer.Ordinal);
    private readonly object _counterInitLock = new();
    private bool _countersInitialized;

    public TenantWorkspaceRegistry(PostgresWorkspaceBridge bridge)
    {
        _bridge = bridge;
    }

    // Always return a fresh isolated empty instance so rejected unauthenticated mutations can never poison other callers.
    public DataStorageService GetUnauthenticatedWorkspace() => DataStorageService.CreateReadOnlyUnauthenticated();

    public void AdvanceGlobalId(string entityKey, int observedId)
    {
        if (string.IsNullOrWhiteSpace(entityKey) || observedId <= 0)
        {
            return;
        }

        _globalMaxIds.AddOrUpdate(entityKey, observedId, (_, current) => Math.Max(current, observedId));
    }

    public void RegisterInitializedWorkspace(int businessId, int branchId, DataStorageService storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        if (businessId <= 0 || branchId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(businessId));
        }

        EnsureGlobalCountersInitialized(forceRefresh: true);
        storage.AttachGlobalIdAllocator(AllocateGlobalId);
        _workspaces[(businessId, branchId)] = storage;
    }

    public DataStorageService GetOrLoadWorkspace(int businessId, int? requestedBranchId = null)
    {
        if (businessId <= 0)
        {
            return GetUnauthenticatedWorkspace();
        }

        // Branch resolution hit the database on every service call; resolved branches are cached per tenant.
        if (!_resolvedBranches.TryGetValue((businessId, requestedBranchId), out var branchId))
        {
            branchId = _bridge.ResolveBranchId(businessId, requestedBranchId);
            if (branchId <= 0)
            {
                return GetUnauthenticatedWorkspace();
            }

            _resolvedBranches[(businessId, requestedBranchId)] = branchId;
        }

        var key = (businessId, branchId);
        if (_workspaces.TryGetValue(key, out var cached) && !cached.IsDiscarded)
        {
            return cached;
        }

        var gate = _loadLocks.GetOrAdd(key, _ => new object());
        lock (gate)
        {
            if (_workspaces.TryGetValue(key, out cached) && !cached.IsDiscarded)
            {
                return cached;
            }

            EnsureGlobalCountersInitialized(forceRefresh: false);
            var workspace = DataStorageService.CreatePostgresBacked();
            _bridge.LoadTenantWorkspace(workspace, businessId, branchId);
            workspace.AttachGlobalIdAllocator(AllocateGlobalId);
            _workspaces[key] = workspace;
            return workspace;
        }
    }

    public void RefreshTenantUsers(int businessId)
    {
        if (businessId <= 0)
        {
            return;
        }

        var matchingWorkspaces = _workspaces
            .Where(kv => kv.Key.BusinessId == businessId)
            .Select(kv => kv.Value)
            .ToList();
        if (matchingWorkspaces.Count == 0)
        {
            return;
        }

        var latestUsers = _bridge.ReadTenantUsers(businessId);
        foreach (var workspace in matchingWorkspaces)
        {
            workspace.ReplaceUsersCache(latestUsers);
        }
    }

    public void InvalidateTenant(int businessId)
    {
        foreach (var key in _workspaces.Keys.Where(k => k.BusinessId == businessId).ToList())
        {
            if (_workspaces.TryRemove(key, out var removed)) removed.IsDiscarded = true;
        }

        foreach (var key in _resolvedBranches.Keys.Where(k => k.BusinessId == businessId).ToList())
        {
            _resolvedBranches.TryRemove(key, out _);
        }
    }

    private void EnsureGlobalCountersInitialized(bool forceRefresh)
    {
        if (_countersInitialized && !forceRefresh)
        {
            return;
        }

        lock (_counterInitLock)
        {
            if (_countersInitialized && !forceRefresh)
            {
                return;
            }

            var dbMaxIds = _bridge.ReadGlobalMaxIds();
            foreach (var (key, maxId) in dbMaxIds)
            {
                _globalMaxIds.AddOrUpdate(key, maxId, (_, current) => Math.Max(current, maxId));
            }

            _countersInitialized = true;
        }
    }

    internal int AllocateGlobalId(string entityKey)
    {
        EnsureGlobalCountersInitialized(forceRefresh: false);

        if (string.Equals(entityKey, "Users", StringComparison.Ordinal))
        {
            AdvanceGlobalId("Users", _bridge.ReadGlobalMaxUserId());
        }

        while (true)
        {
            var current = _globalMaxIds.GetOrAdd(entityKey, 0);
            if (current >= int.MaxValue - 1)
            {
                throw new InvalidOperationException($"Se agotaron los identificadores de {entityKey}.");
            }

            var next = current + 1;
            if (_globalMaxIds.TryUpdate(entityKey, next, current))
            {
                return next;
            }
        }
    }
}
