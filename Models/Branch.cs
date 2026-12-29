namespace GastroApp.Models;

/// <summary>Represents an operational branch belonging to a business tenant.</summary>
public class Branch : ITenantScoped
{
    public int Id { get; set; }
    public int BusinessId { get; set; }
    public Business? Business { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public bool IsMain { get; set; }
    public bool IsActive { get; set; } = true;
    public const int MaxPublicMenuCodeLength = 16;

    /// <summary>Address of its public menu, without a login. Null when it is not published.</summary>
    public string? PublicMenuCode { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
