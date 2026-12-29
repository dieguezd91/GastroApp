namespace GastroApp.Models;

/// <summary>The current ticket of this application in ARCA. It belongs to the provider, not to a business.</summary>
public class ArcaAccessTicket
{
    public ArcaEnvironment Environment { get; set; }

    /// <summary>Encrypted.</summary>
    public byte[] Content { get; set; } = [];
}
