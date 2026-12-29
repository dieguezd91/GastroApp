using System.Text.Json;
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

    // Sessions opened before this was recorded keep null.
    public int? OpenedByUserId { get; set; }
    public string? OpenedByUsername { get; set; }

    /// <summary>Append-only list of <see cref="CashHandover"/>; use <see cref="Handovers"/> to read it.</summary>
    public string? HandoversJson { get; set; }

    [JsonIgnore]
    public IReadOnlyList<CashHandover> Handovers =>
        string.IsNullOrEmpty(HandoversJson) ? [] : JsonSerializer.Deserialize<List<CashHandover>>(HandoversJson) ?? [];

    /// <summary>Who answers for the cash of the session now: the last one who received it, or who opened it.</summary>
    [JsonIgnore]
    public (int? UserId, string? Username) Responsible =>
        Handovers.LastOrDefault() is { } last ? (last.ToUserId, last.ToUsername) : (OpenedByUserId, OpenedByUsername);

    internal void AddHandover(CashHandover handover) =>
        HandoversJson = JsonSerializer.Serialize(Handovers.Append(handover));

    public decimal ExpectedAmount { get; set; }
    public decimal Difference => FinalAmount - ExpectedAmount;

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }
}
