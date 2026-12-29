namespace GastroApp.Models;

/// <summary>
/// Argentine wall-clock time, whatever the time zone of the server. Operational dates (sales, cash, stock) are kept
/// in this time in memory; the database stores them in UTC.
/// </summary>
public static class BusinessClock
{
    // Argentina has a single time zone. The fallback covers hosts without the time zone database.
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.TryFindSystemTimeZoneById("America/Argentina/Buenos_Aires", out var zone)
            ? zone
            : TimeZoneInfo.CreateCustomTimeZone("Argentina", TimeSpan.FromHours(-3), "Argentina", "Argentina");

    public static DateTime Now => FromUtc(DateTime.UtcNow);
    public static DateTime Today => Now.Date;

    public static DateTime FromUtc(DateTime utc) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone), DateTimeKind.Unspecified);

    /// <summary>A value without kind is Argentine time; UTC and server-local values keep their instant.</summary>
    public static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => TimeZoneInfo.ConvertTimeToUtc(value, Zone)
    };
}
