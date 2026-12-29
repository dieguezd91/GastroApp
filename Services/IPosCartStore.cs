using GastroApp.Models;

namespace GastroApp.Services;

public sealed record PosCartSnapshot(Sale Cart, Guid ClientOperationId, DateTime UpdatedAtUtc);

public sealed record SuspendedPosCartSummary(
    int Id,
    string Label,
    int ItemCount,
    decimal Total,
    string OwnerUsername,
    DateTime UpdatedAtUtc);

/// <summary>Persists active and suspended POS carts on the server across circuit reconnects and navigation.</summary>
public interface IPosCartStore
{
    PosCartSnapshot? GetActiveCart(User actor, int branchId = 1, string cashPoint = CashRegister.DefaultPointName);
    void SaveActiveCart(User actor, Sale cart, Guid clientOperationId, int branchId = 1, string cashPoint = CashRegister.DefaultPointName);
    void ClearActiveCart(User actor, int branchId = 1, string cashPoint = CashRegister.DefaultPointName);
    IReadOnlyList<SuspendedPosCartSummary> GetSuspendedCarts(User actor, int branchId = 1);
    SuspendedPosCartSummary SuspendActiveCart(User actor, Sale cart, Guid clientOperationId, string? label = null, int branchId = 1, string cashPoint = CashRegister.DefaultPointName);
    PosCartSnapshot ResumeSuspendedCart(User actor, int draftId, int branchId = 1, string cashPoint = CashRegister.DefaultPointName);
    void DiscardSuspendedCart(User actor, int draftId, int branchId = 1);
    void ClearAllForBusiness(int businessId);
}
