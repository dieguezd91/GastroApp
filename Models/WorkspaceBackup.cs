namespace GastroApp.Models;

public enum BackupReason
{
    Manual = 0,
    BeforeReset = 1,
    BeforeRestore = 2
}

/// <summary>A copy of everything a business loaded, to bring it back after a mistake. It lives in the same database.</summary>
public class WorkspaceBackup
{
    /// <summary>The older ones are deleted.</summary>
    public const int MaxPerBusiness = 10;

    public int Id { get; set; }
    public int BusinessId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public BackupReason Reason { get; set; }

    /// <summary>What helps to recognize it.</summary>
    public int Products { get; set; }
    public int Sales { get; set; }

    /// <summary>Highest identifiers when it was made, so that nobody else gets one that it would need.</summary>
    public string MaxIdsJson { get; set; } = "{}";

    /// <summary>Compressed rows of every table.</summary>
    public byte[] Content { get; set; } = [];
}

public sealed record BackupInfo(int Id, DateTime CreatedAtUtc, string CreatedBy, BackupReason Reason, int Products, int Sales, int Bytes);
