namespace GastroApp.Models;

/// <summary>Change of the person responsible for an open cash session, with the cash counted at that moment.</summary>
public sealed record CashHandover(DateTime Date, int? FromUserId, string? FromUsername, int ToUserId, string ToUsername,
    decimal ExpectedAmount, decimal CountedAmount, string? Reason)
{
    public decimal Difference => CountedAmount - ExpectedAmount;
}
