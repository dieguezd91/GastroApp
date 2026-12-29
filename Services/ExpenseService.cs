using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>The expenses of a branch that are not purchases of ingredients.</summary>
public class ExpenseService(ITenantStorageAccessor storageAccessor, IDbContextFactory<GastroDbContext> database)
{
    public const decimal MaxAmount = 9_999_999_999m;

    /// <summary>The ones of those days that were not removed, the latest first.</summary>
    public async Task<IReadOnlyList<Expense>> GetAsync(DateOnly from, DateOnly to, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var businessId = RequireActor(actor).BusinessId;
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        return await db.Expenses.AsNoTracking()
            .Where(e => e.BusinessId == businessId && e.BranchId == branchId && e.RemovedAtUtc == null && e.Day >= from && e.Day <= to)
            .OrderByDescending(e => e.Day).ThenByDescending(e => e.Id).ToListAsync(cancellationToken);
    }

    /// <summary>Repeating it with the same operation stores it only once.</summary>
    public async Task<Expense> AddAsync(Guid operationId, DateOnly day, string? category, string? description, decimal amount,
        User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var user = RequireActor(actor);
        var text = description?.Trim();
        if (operationId == Guid.Empty) throw new ArgumentException("El identificador de operación no puede ser vacío.", nameof(operationId));
        if (!Expense.Categories.Contains(category)) throw new InvalidOperationException("Elegí una categoría.");
        if (amount is <= 0m or > MaxAmount || Math.Round(amount, 2) != amount)
            throw new InvalidOperationException("El importe tiene que ser mayor que cero y tener hasta dos decimales.");
        if (text?.Length > Expense.MaxDescriptionLength)
            throw new InvalidOperationException($"El detalle admite hasta {Expense.MaxDescriptionLength} caracteres.");
        if (day > DateOnly.FromDateTime(BusinessClock.Today)) throw new InvalidOperationException("La fecha no puede ser futura.");
        if (day < DateOnly.FromDateTime(BusinessClock.Today).AddYears(-5)) throw new InvalidOperationException("La fecha es demasiado antigua.");

        await using var db = await database.CreateDbContextAsync(cancellationToken);
        var expense = new Expense
        {
            BusinessId = user.BusinessId, BranchId = branchId, ClientOperationId = operationId, Day = day, Category = category!,
            Description = string.IsNullOrEmpty(text) ? null : text, Amount = amount, Username = user.Username, CreatedAtUtc = DateTime.UtcNow
        };
        db.Expenses.Add(expense);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return expense;
        }
        catch (DbUpdateException)
        {
            // The first attempt was stored and its answer was lost.
            var stored = await db.Expenses.AsNoTracking()
                .FirstOrDefaultAsync(e => e.BusinessId == user.BusinessId && e.ClientOperationId == operationId, cancellationToken);
            if (stored == null) throw;
            return stored;
        }
    }

    public async Task RemoveAsync(int id, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var user = RequireActor(actor);
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        await db.Expenses.Where(e => e.Id == id && e.BusinessId == user.BusinessId && e.BranchId == branchId && e.RemovedAtUtc == null)
            .ExecuteUpdateAsync(e => e.SetProperty(x => x.RemovedAtUtc, DateTime.UtcNow).SetProperty(x => x.RemovedBy, user.Username), cancellationToken);
    }

    private User RequireActor(User? actor)
    {
        storageAccessor.RequireModuleAccess(AppModule.PosAndCash);
        var storage = storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        return storage.RequireLivePermission(actor, Permission.ViewReports);
    }
}
