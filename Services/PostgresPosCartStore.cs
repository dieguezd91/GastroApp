using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>PostgreSQL-backed server storage for active and suspended POS carts.</summary>
public class PostgresPosCartStore : IPosCartStore
{
    private const int MaxSaveAttempts = 3;
    private readonly IDbContextFactory<GastroDbContext> _dbFactory;

    public PostgresPosCartStore(IDbContextFactory<GastroDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public PosCartSnapshot? GetActiveCart(User actor, int branchId = 1, string cashPoint = CashRegister.DefaultPointName)
    {
        using var db = _dbFactory.CreateDbContext();
        var live = RequireLiveSeller(db, actor);

        var draft = db.PosCartDrafts
            .AsNoTracking()
            .Include(d => d.Lines.OrderBy(l => l.LineIndex))
            .FirstOrDefault(d =>
                d.BusinessId == live.BusinessId &&
                d.BranchId == branchId &&
                d.OwnerUserId == live.Id &&
                d.CashPoint == cashPoint &&
                d.Status == PosCartStatus.Active);

        return draft == null ? null : ToSnapshot(draft);
    }

    public void SaveActiveCart(User actor, Sale cart, Guid clientOperationId, int branchId = 1, string cashPoint = CashRegister.DefaultPointName)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                TrySaveActiveCart(actor, cart, clientOperationId, branchId, cashPoint);
                return;
            }
            // Another device of the same operator created or removed the draft meanwhile: the last one to save wins.
            catch (DbUpdateException) when (attempt < MaxSaveAttempts)
            {
            }
        }
    }

    private void TrySaveActiveCart(User actor, Sale cart, Guid clientOperationId, int branchId, string cashPoint)
    {
        if (clientOperationId == Guid.Empty)
        {
            throw new InvalidOperationException("El identificador de operación no puede ser vacío.");
        }

        using var db = _dbFactory.CreateDbContext();
        var live = RequireLiveSeller(db, actor);
        using var tx = db.Database.BeginTransaction();

        var existing = db.PosCartDrafts
            .Include(d => d.Lines)
            .FirstOrDefault(d =>
                d.BusinessId == live.BusinessId &&
                d.BranchId == branchId &&
                d.OwnerUserId == live.Id &&
                d.CashPoint == cashPoint &&
                d.Status == PosCartStatus.Active);

        if (cart?.Items == null || cart.Items.Count == 0)
        {
            if (existing != null)
            {
                db.PosCartDrafts.Remove(existing);
                db.SaveChanges();
            }
            tx.Commit();
            return;
        }

        var now = DateTime.UtcNow;
        if (existing == null)
        {
            var draft = new PosCartDraft
            {
                BusinessId = live.BusinessId,
                BranchId = branchId,
                OwnerUserId = live.Id,
                OwnerUsername = live.Username,
                CashPoint = cashPoint,
                Status = PosCartStatus.Active,
                ClientOperationId = clientOperationId,
                DiscountType = cart.DiscountType,
                DiscountValue = cart.DiscountValue,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                Lines = BuildLines(cart.Items)
            };
            db.PosCartDrafts.Add(draft);
        }
        else
        {
            existing.OwnerUsername = live.Username;
            existing.ClientOperationId = clientOperationId;
            existing.DiscountType = cart.DiscountType;
            existing.DiscountValue = cart.DiscountValue;
            existing.UpdatedAtUtc = now;
            db.PosCartDraftLines.RemoveRange(existing.Lines);
            existing.Lines = BuildLines(cart.Items);
        }

        db.SaveChanges();
        tx.Commit();
    }

    public void ClearActiveCart(User actor, int branchId = 1, string cashPoint = CashRegister.DefaultPointName)
    {
        using var db = _dbFactory.CreateDbContext();
        var live = RequireLiveSeller(db, actor);

        db.PosCartDrafts
            .Where(d =>
                d.BusinessId == live.BusinessId &&
                d.BranchId == branchId &&
                d.OwnerUserId == live.Id &&
                d.CashPoint == cashPoint &&
                d.Status == PosCartStatus.Active)
            .ExecuteDelete();
    }

    public IReadOnlyList<SuspendedPosCartSummary> GetSuspendedCarts(User actor, int branchId = 1)
    {
        using var db = _dbFactory.CreateDbContext();
        var live = RequireLiveSeller(db, actor);

        var drafts = db.PosCartDrafts
            .AsNoTracking()
            .Include(d => d.Lines.OrderBy(l => l.LineIndex))
            .Where(d =>
                d.BusinessId == live.BusinessId &&
                d.BranchId == branchId &&
                d.Status == PosCartStatus.Suspended)
            .OrderByDescending(d => d.UpdatedAtUtc)
            .ThenByDescending(d => d.Id)
            .ToList();

        return drafts.Select(ToSummary).ToList().AsReadOnly();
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

        using var db = _dbFactory.CreateDbContext();
        var live = RequireLiveSeller(db, actor);
        using var tx = db.Database.BeginTransaction();

        var now = DateTime.UtcNow;
        var resolvedLabel = NormalizeLabel(label, now);

        var existingActive = db.PosCartDrafts
            .Include(d => d.Lines)
            .FirstOrDefault(d =>
                d.BusinessId == live.BusinessId &&
                d.BranchId == branchId &&
                d.OwnerUserId == live.Id &&
                d.CashPoint == cashPoint &&
                d.Status == PosCartStatus.Active);

        PosCartDraft target;
        if (existingActive != null)
        {
            existingActive.OwnerUsername = live.Username;
            existingActive.Status = PosCartStatus.Suspended;
            existingActive.ClientOperationId = clientOperationId;
            existingActive.Label = resolvedLabel;
            existingActive.DiscountType = cart.DiscountType;
            existingActive.DiscountValue = cart.DiscountValue;
            existingActive.UpdatedAtUtc = now;
            db.PosCartDraftLines.RemoveRange(existingActive.Lines);
            existingActive.Lines = BuildLines(cart.Items);
            target = existingActive;
        }
        else
        {
            target = new PosCartDraft
            {
                BusinessId = live.BusinessId,
                BranchId = branchId,
                OwnerUserId = live.Id,
                OwnerUsername = live.Username,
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
            db.PosCartDrafts.Add(target);
        }

        db.SaveChanges();
        tx.Commit();
        return ToSummary(target);
    }

    public PosCartSnapshot ResumeSuspendedCart(User actor, int draftId, int branchId = 1, string cashPoint = CashRegister.DefaultPointName)
    {
        using var db = _dbFactory.CreateDbContext();
        var live = RequireLiveSeller(db, actor);
        using var tx = db.Database.BeginTransaction();

        var target = db.PosCartDrafts
            .Include(d => d.Lines.OrderBy(l => l.LineIndex))
            .FirstOrDefault(d =>
                d.BusinessId == live.BusinessId &&
                d.BranchId == branchId &&
                d.Id == draftId &&
                d.Status == PosCartStatus.Suspended)
            ?? throw new InvalidOperationException("La venta en espera ya no existe.");

        var now = DateTime.UtcNow;
        var currentActive = db.PosCartDrafts
            .Include(d => d.Lines)
            .FirstOrDefault(d =>
                d.BusinessId == live.BusinessId &&
                d.BranchId == branchId &&
                d.OwnerUserId == live.Id &&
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
                db.PosCartDrafts.Remove(currentActive);
            }

            // Flush before activating target so unique active index IX_PosCartDrafts_ActivePerOperatorAndPoint stays valid.
            db.SaveChanges();
        }

        target.OwnerUserId = live.Id;
        target.OwnerUsername = live.Username;
        target.CashPoint = cashPoint;
        target.Status = PosCartStatus.Active;
        target.Label = null;
        target.UpdatedAtUtc = now;

        db.SaveChanges();
        tx.Commit();
        return ToSnapshot(target);
    }

    public void DiscardSuspendedCart(User actor, int draftId, int branchId = 1)
    {
        using var db = _dbFactory.CreateDbContext();
        var live = RequireLiveSeller(db, actor);

        db.PosCartDrafts
            .Where(d =>
                d.BusinessId == live.BusinessId &&
                d.BranchId == branchId &&
                d.Id == draftId &&
                d.Status == PosCartStatus.Suspended)
            .ExecuteDelete();
    }

    public void ClearAllForBusiness(int businessId)
    {
        using var db = _dbFactory.CreateDbContext();
        db.PosCartDrafts
            .Where(d => d.BusinessId == businessId)
            .ExecuteDelete();
    }

    private static User RequireLiveSeller(GastroDbContext db, User? actor)
    {
        if (actor == null || actor.Id <= 0 || !actor.IsActive || string.IsNullOrWhiteSpace(actor.Username))
        {
            throw new UnauthorizedAccessException("Se requiere un usuario vigente para operar en el punto de venta.");
        }

        var live = db.Users
            .AsNoTracking()
            .FirstOrDefault(u => u.Id == actor.Id && u.BusinessId == actor.BusinessId);

        if (live == null || !live.IsActive
            || string.IsNullOrWhiteSpace(live.Username)
            || live.Username != actor.Username
            || live.PasswordHash != actor.PasswordHash
            || live.Role != actor.Role
            || !RolePermissions.HasPermission(live.Role, Permission.SellPos))
        {
            throw new UnauthorizedAccessException("Tu usuario no tiene permiso vigente para operar el punto de venta.");
        }

        return live;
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
