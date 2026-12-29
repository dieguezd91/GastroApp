using System.Text.Json.Serialization;

namespace GastroApp.Models;

/// <summary>The last orders of a customer, the latest first, and how many they made without counting the cancelled ones.</summary>
public sealed record CustomerHistory(IReadOnlyList<Order> Orders, int Count);

/// <summary>Somebody who orders by phone. The phone identifies them; the rest is what they said the last time.</summary>
public class Customer
{
    public const int MaxNameLength = 30;
    public const int MaxPhoneLength = 30;
    public const int MaxAddressLength = 160;

    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; }

    public string Name { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string PhoneKey { get; set; } = string.Empty;
    public string? Address { get; set; }
    /// <summary>Floor, bell, references.</summary>
    public string? AddressNotes { get; set; }
    public string? Zone { get; set; }
    public DateTime LastOrderAtUtc { get; set; }

    /// <summary>The same phone however it was written: "+54 9 11 5555-4444" and "011 5555 4444" are one. Null when it is not a phone.</summary>
    public static string? KeyOf(string? phone)
    {
        var digits = new string((phone ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        return digits.Length < 6 ? null : digits[^Math.Min(10, digits.Length)..];
    }
}
