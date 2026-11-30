using System.Text.Json.Serialization;

namespace GastroApp.Models;

public class User : ITenantScoped
{
    public int Id { get; set; }
    public int BusinessId { get; set; } = 1;
    public int? DefaultBranchId { get; set; }
    public string Username { get; set; } = string.Empty;

    [JsonIgnore]
    public string NormalizedUsername { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string? PinHash { get; set; }
    public UserRole Role { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? DefaultBranch { get; set; }

    public bool VerifyPassword(string password, string passwordHash)
    {
        return BCrypt.Net.BCrypt.Verify(password, passwordHash);
    }
}
