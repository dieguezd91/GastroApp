using System.Text.Json.Serialization;

namespace GastroApp.Models;

public class CashRegister : IBranchScoped
{
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; } = 1;

    [JsonIgnore]
    public int BranchId { get; set; } = 1;

    public const string DefaultPointName = "Caja principal";

    /// <summary>Collection point where the session was opened. Each point has at most one open session.</summary>
    public string PointName { get; set; } = DefaultPointName;

    public DateTime OpenDate { get; set; }
    public decimal InitialAmount { get; set; }
    public decimal FinalAmount { get; set; }
    public bool IsOpen { get; set; }
    public DateTime? CloseDate { get; set; }

    public decimal ExpectedAmount { get; set; }
    public decimal Difference => FinalAmount - ExpectedAmount;

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }
}
