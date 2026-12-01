using GastroApp.Models;

namespace GastroApp.Services;

public sealed class ArcaOptions
{
    public const string SectionName = "Fiscal:Arca";

    public bool Enabled { get; set; }
    public ArcaEnvironment Environment { get; set; } = ArcaEnvironment.Homologation;
    public string WsaaHomologationUrl { get; set; } = "https://wsaahomo.afip.gov.ar/ws/services/LoginCms";
    public string WsfeHomologationUrl { get; set; } = "https://wswhomo.afip.gov.ar/wsfev1/service.asmx";
    public string WsaaProductionUrl { get; set; } = "https://wsaa.afip.gov.ar/ws/services/LoginCms";
    public string WsfeProductionUrl { get; set; } = "https://servicios1.afip.gov.ar/wsfev1/service.asmx";

    /// <summary>Allows local/staging end-to-end verification without live AFIP/ARCA certificates.</summary>
    public bool UseSimulatedHomologation { get; set; }

    /// <summary>Injected at runtime via user-secrets or environment variables when Enabled = true.</summary>
    public string Token { get; set; } = string.Empty;
    public string Sign { get; set; } = string.Empty;
}
