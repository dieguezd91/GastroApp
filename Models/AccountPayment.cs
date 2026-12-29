using System.Text.Json.Serialization;

namespace GastroApp.Models;

/// <summary>
/// Money a table paid before its account was charged. It is already in the register; the sale that charges the rest
/// takes it as one of its payments. One record per payment method.
/// </summary>
public class AccountPayment : IBranchScoped
{
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; }

    [JsonIgnore]
    public int BranchId { get; set; }

    public int AccountId { get; set; }
    /// <summary>Shared by the methods of the same payment; repeating it stores nothing twice.</summary>
    public Guid ClientOperationId { get; set; }
    public PaymentMethod PaymentMethod { get; set; }
    public decimal Amount { get; set; }
    public decimal? ReceivedAmount { get; set; }
    public decimal TipAmount { get; set; }
    public int CashRegisterId { get; set; }
    public DateTime Date { get; set; }
    public int UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    /// <summary>The sale that took it. Null while the account is not fully charged.</summary>
    public int? SaleId { get; set; }
    /// <summary>It was registered by mistake and given back.</summary>
    public DateTime? VoidedAt { get; set; }

    [JsonIgnore]
    public bool IsPending => SaleId == null && VoidedAt == null;
}
