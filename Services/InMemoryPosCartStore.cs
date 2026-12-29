using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Thread-safe server-memory store for active and suspended POS carts when running without PostgreSQL.</summary>
public class InMemoryPosCartStore : IPosCartStore
{
    private readonly object _lock = new();
    private readonly List<PosCartDraft> _drafts = new();
    private int _nextId = 1;

    public InMemoryPosCartStore(DataStorageService? storage = null)
    {
        if (storage != null)
        {
            storage.OnWorkspaceReset += ClearAllWorkspaces;
        }
    }

    public PosCartSnapshot? GetActiveCart(User actor, int branchId = 1, string cashPoint = CashRegister.DefaultPointName)
    {
        var seller = RequireSeller(actor);
        lock (_lock)
        {
            var draft = _drafts.FirstOrDefault(d =>
                d.BusinessId == seller.BusinessId &&
                d.BranchId == branchId &&
                d.OwnerUserId == seller.Id &&
                d.CashPoint == cashPoint &&
                d.Status == PosCartStatus.Active);

            return draft == null ? null : ToSnapshot(draft);
        }
    }

    public void SaveActiveCart(User actor, Sale cart, Guid clientOperationId, int branchId = 1, string cashPoint = CashRegister.DefaultPointName)
    {
        if (clientOperationId == Guid.Empty)
        {
            throw new InvalidOperationException("El identificador de operación no puede ser vacío.");
        }

        var seller = RequireSeller(actor);
        lock (_lock)
        {
            var existing = _drafts.FirstOrDefault(d =>
                d.BusinessId == seller.BusinessId &&
                d.BranchId == branchId &&
                d.OwnerUserId == seller.Id &&
                d.CashPoint == cashPoint &&
                d.Status == PosCartStatus.Active);

            if (cart?.Items == null || cart.Items.Count == 0)
            {
                if (existing != null)
                {
                    _drafts.Remove(existing);
                }
                return;
            }

            var now = DateTime.UtcNow;
            if (existing == null)
            {
                _drafts.Add(new PosCartDraft
                {
                    Id = _nextId++,
                    BusinessId = seller.BusinessId,
                    BranchId = branchId,
                    OwnerUserId = seller.Id,
                    OwnerUsername = seller.Username,
                    CashPoint = cashPoint,
                    Status = PosCartStatus.Active,
                    ClientOperationId = clientOperationId,
                    DiscountType = cart.DiscountType,
                    DiscountValue = cart.DiscountValue,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    Lines = BuildLines(cart.Items)
                });
            }
            else
            {
                existing.OwnerUsername = seller.Username;
                existing.ClientOperationId = clientOperationId;
                existing.DiscountType = cart.DiscountType;
                existing.DiscountValue = cart.DiscountValue;
                existing.UpdatedAtUtc = now;
                existing.Lines = BuildLines(cart.Items);
            }
        }
    }

    public void ClearActiveCart(User actor, int branchId = 1, string cashPoint = CashRegister.DefaultPointName)
    {
        var seller = RequireSeller(actor);
        lock (_lock)
        {
            _drafts.RemoveAll(d =>
                d.BusinessId == seller.BusinessId &&
                d.BranchId == branchId &&
                d.OwnerUserId == seller.Id &&
                d.CashPoint == cashPoint &&
                d.Status == PosCartStatus.Active);
        }
    }

    public IReadOnlyList<SuspendedPosCartSummary> GetSuspendedCarts(User actor, int branchId = 1)
    {
        var seller = RequireSeller(actor);
        lock (_lock)
        {
            return _drafts
                .Where(d =>
                    d.BusinessId == seller.BusinessId &&
                    d.BranchId == branchId &&
                    d.Status == PosCartStatus.Suspended)
                .OrderByDescending(d => d.UpdatedAtUtc)
                .ThenByDescending(d => d.Id)
                .Select(ToSummary)
                .ToList()
                .AsReadOnly();
        }
    }

    public SuspendedPosCartSummary SuspendActiveCart(
        User actor,
        Sale cart,
        Guid clientOperationId,
        string? label = null,
        int branchId = 1, string cashPoint = CashRegister.DefaultPointName)
    {
        if (clientOperationId == Guid.Empty)
        {
            throw new InvalidOperationException("El identificador de operación no puede ser vacío.");
        }
        if (cart?.Items == null || cart.Items.Count == 0)
        {
            throw new InvalidOperationException("No hay productos en el carrito para guardar en espera.");
        }

        var seller = RequireSeller(actor);
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var resolvedLabel = NormalizeLabel(label, now);
            var existingActive = _drafts.FirstOrDefault(d =>
                d.BusinessId == seller.BusinessId &&
                d.BranchId == branchId &&
                d.OwnerUserId == seller.Id &&
                d.CashPoint == cashPoint &&
                d.Status == PosCartStatus.Active);

            PosCartDraft target;
            if (existingActive != null)
            {
                existingActive.OwnerUsername = seller.Username;
                existingActive.Status = PosCartStatus.Suspended;
                existingActive.ClientOperationId = clientOperationId;
                existingActive.Label = resolvedLabel;
                existingActive.DiscountType = cart.DiscountType;
                existingActive.DiscountValue = cart.DiscountValue;
                existingActive.UpdatedAtUtc = now;
                existingActive.Lines = BuildLines(cart.Items);
                target = existingActive;
            }
            else
            {
                target = new PosCartDraft
                {
                    Id = _nextId++,
                    BusinessId = seller.BusinessId,
                    BranchId = branchId,
                    OwnerUserId = seller.Id,
                    OwnerUsername = seller.Username,
                    CashPoint = cashPoint,
                    Status = PosCartStatus.Suspended,
                    ClientOperationId = clientOperationId,
                    Label = resolvedLabel,
                    DiscountType = cart.DiscountType,
                    DiscountValue = cart.DiscountValue,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    Lines = BuildLines(cart.Items)
                };
                _drafts.Add(target);
            }

            return ToSummary(target);
        }
    }

    public PosCartSnapshot ResumeSuspendedCart(User actor, int draftId, int branchId = 1, string cashPoint = CashRegister.DefaultPointName)
    {
        var seller = RequireSeller(actor);
        lock (_lock)
        {
            var target = _drafts.FirstOrDefault(d =>
                d.BusinessId == seller.BusinessId &&
                d.BranchId == branchId &&
                d.Id == draftId &&
                d.Status == PosCartStatus.Suspended)
                ?? throw new InvalidOperationException("La venta en espera ya no existe.");

            var now = DateTime.UtcNow;
            var currentActive = _drafts.FirstOrDefault(d =>
                d.BusinessId == seller.BusinessId &&
                d.BranchId == branchId &&
                d.OwnerUserId == seller.Id &&
                d.CashPoint == cashPoint &&
                d.Status == PosCartStatus.Active);

            if (currentActive != null)
            {
                if (currentActive.Lines.Count > 0)
                {
                    currentActive.Status = PosCartStatus.Suspended;
                    currentActive.Label = NormalizeLabel(currentActive.Label, now);
                    currentActive.UpdatedAtUtc = now;
                }
                else
                {
                    _drafts.Remove(currentActive);
                }
            }

            target.OwnerUserId = seller.Id;
            target.OwnerUsername = seller.Username;
            target.CashPoint = cashPoint;
            target.Status = PosCartStatus.Active;
            target.Label = null;
            target.UpdatedAtUtc = now;
            return ToSnapshot(target);
        }
    }

    public void DiscardSuspendedCart(User actor, int draftId, int branchId = 1)
    {
        var seller = RequireSeller(actor);
        lock (_lock)
        {
            _drafts.RemoveAll(d =>
                d.BusinessId == seller.BusinessId &&
                d.BranchId == branchId &&
                d.Id == draftId &&
                d.Status == PosCartStatus.Suspended);
        }
    }

    public void ClearAllForBusiness(int businessId)
    {
        lock (_lock)
        {
            _drafts.RemoveAll(d => d.BusinessId == businessId);
        }
    }

    private void ClearAllWorkspaces()
    {
        lock (_lock)
        {
            _drafts.Clear();
        }
    }

    private static User RequireSeller(User? actor)
    {
        if (actor == null || actor.Id <= 0 || !actor.IsActive || string.IsNullOrWhiteSpace(actor.Username)
            || !RolePermissions.HasPermission(actor.Role, Permission.SellPos))
        {
            throw new UnauthorizedAccessException("Tu usuario no tiene permiso vigente para operar el punto de venta.");
        }

        return actor;
    }

    private static List<PosCartDraftLine> BuildLines(IEnumerable<SaleItem> items) =>
        items.Select((item, index) => new PosCartDraftLine
        {
            LineIndex = index,
            ProductId = item.ProductId,
            ProductName = item.ProductName ?? string.Empty,
            Price = item.Price,
            Quantity = item.Quantity,
            Notes = string.IsNullOrWhiteSpace(item.Notes) ? null : item.Notes.Trim(),
            SelectedOptionsSummary = string.IsNullOrWhiteSpace(item.SelectedOptionsSummary) ? null : item.SelectedOptionsSummary.Trim(),
            DiscountType = item.DiscountType,
            DiscountValue = item.DiscountValue
        }).ToList();

    private static PosCartSnapshot ToSnapshot(PosCartDraft draft)
    {
        var sale = new Sale
        {
            DiscountType = draft.DiscountType,
            DiscountValue = draft.DiscountValue,
            Items = draft.Lines
                .OrderBy(l => l.LineIndex)
                .Select(l => new SaleItem
                {
                    ProductId = l.ProductId,
                    ProductName = l.ProductName,
                    Price = l.Price,
                    Quantity = l.Quantity,
                    Notes = l.Notes,
                    SelectedOptionsSummary = l.SelectedOptionsSummary,
                    DiscountType = l.DiscountType,
                    DiscountValue = l.DiscountValue
                }).ToList()
        };

        return new PosCartSnapshot(sale, draft.ClientOperationId, draft.UpdatedAtUtc);
    }

    private static SuspendedPosCartSummary ToSummary(PosCartDraft draft)
    {
        var sale = ToSnapshot(draft).Cart;
        var count = (int)Math.Min(int.MaxValue, sale.Items.Sum(i => (long)i.Quantity));
        return new SuspendedPosCartSummary(
            draft.Id,
            NormalizeLabel(draft.Label, draft.UpdatedAtUtc),
            count,
            sale.Total,
            draft.OwnerUsername,
            draft.UpdatedAtUtc);
    }

    private static string NormalizeLabel(string? label, DateTime timestampUtc)
    {
        var trimmed = label?.Trim();
        return string.IsNullOrWhiteSpace(trimmed)
            ? $"Espera · {BusinessClock.FromUtc(timestampUtc):HH:mm}"
            : trimmed.Length > 120 ? trimmed[..120] : trimmed;
    }
}
