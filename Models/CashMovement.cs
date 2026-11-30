using System.Text.Json.Serialization;

namespace GastroApp.Models;

public class CashMovement : IBranchScoped
{
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; } = 1;

    [JsonIgnore]
    public int BranchId { get; set; } = 1;

    public int CashRegisterId { get; set; }
    public DateTime Date { get; set; }
    public CashMovementType Type { get; set; }
    public decimal Amount { get; set; }
    public int? SaleId { get; set; }
    public int? UserId { get; set; }
    public string? Username { get; set; }
    public string? Reason { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid? ClientOperationId { get; set; }

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }

    [JsonIgnore]
    public CashRegister? CashRegister { get; set; }
}
