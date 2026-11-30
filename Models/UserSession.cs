namespace GastroApp.Models;

/// <summary>Server-side revocable authentication session backed by an HttpOnly cookie token hash.</summary>
public class UserSession : ITenantScoped
{
    public Guid Id { get; set; }
    public int BusinessId { get; set; }
    public int? BranchId { get; set; }
    public int UserId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public string PasswordHashSnapshot { get; set; } = string.Empty;
    public string DeviceLabel { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime LastSeenAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public string? RevokedReason { get; set; }

    public Business? Business { get; set; }
    public Branch? Branch { get; set; }
    public User? User { get; set; }

    public bool IsValidAt(DateTime utcNow)
        => !RevokedAtUtc.HasValue && ExpiresAtUtc > utcNow;
}
