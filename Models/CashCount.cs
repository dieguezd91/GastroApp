using System.Text.Json.Serialization;

namespace GastroApp.Models;

// Definitive physical count stored once per closed session; legacy sessions have none.
public class CashCount : IBranchScoped
{
    [JsonIgnore]
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; } = 1;

    [JsonIgnore]
    public int BranchId { get; set; } = 1;

    public int CashRegisterId { get; set; }
    public DateTime CountedAt { get; set; }
    public int UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public List<CashCountLine> Lines { get; set; } = new();
    public decimal ExpectedAmount { get; set; }
    public decimal CountedAmount { get; set; }
    public decimal Difference { get; set; }
    public string? Reason { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid? ClientOperationId { get; set; }

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }

    [JsonIgnore]
    public CashRegister? CashRegister { get; set; }

    public CashCount Clone() => new()
    {
        Id = Id, BusinessId = BusinessId, BranchId = BranchId,
        CashRegisterId = CashRegisterId, CountedAt = CountedAt, UserId = UserId, Username = Username,
        Lines = Lines.Select(l => l.Clone()).ToList(), ExpectedAmount = ExpectedAmount,
        CountedAmount = CountedAmount, Difference = Difference, Reason = Reason,
        ClientOperationId = ClientOperationId
    };
}

public class CashCountLine
{
    [JsonIgnore]
    public int Id { get; set; }

    [JsonIgnore]
    public int CashCountId { get; set; }

    public decimal Denomination { get; set; }
    public int Quantity { get; set; }
    public decimal Subtotal { get; set; }

    public CashCountLine Clone() => new() { Denomination = Denomination, Quantity = Quantity, Subtotal = Subtotal };
}
