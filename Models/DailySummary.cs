using System.Text.Json.Serialization;

namespace GastroApp.Models;

public class DailySummary : IBranchScoped
{
    [JsonIgnore]
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; } = 1;

    [JsonIgnore]
    public int BranchId { get; set; } = 1;

    public DateTime Date { get; set; }
    public decimal TotalSales { get; set; }
    public int SalesCount { get; set; }
    public string TopProduct { get; set; } = string.Empty;
    public int TopProductQuantity { get; set; }
    public decimal InitialCash { get; set; }
    public decimal FinalCash { get; set; }
    public decimal Difference { get; set; }
    public int? CashRegisterId { get; set; } // null for summaries created before the cash count

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }

    [JsonIgnore]
    public CashRegister? CashRegister { get; set; }
}
