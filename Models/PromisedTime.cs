namespace GastroApp.Models;

/// <summary>The day and time a customer asked for, as they are written in the form.</summary>
public sealed record PromisedTime(DateOnly Day, TimeOnly? Time = null, KitchenNotice Notice = KitchenNotice.SameDay)
{
    public static PromisedTime Today => new(DateOnly.FromDateTime(BusinessClock.Today));

    public static PromisedTime Of(DateTime? promisedAtUtc) => promisedAtUtc is not { } utc ? Today
        : BusinessClock.FromUtc(utc) is var local ? new(DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local)) : Today;

    public bool IsAnotherDay => Day > DateOnly.FromDateTime(BusinessClock.Today);

    /// <summary>Null without time, which only an order for today can leave out.</summary>
    public DateTime? Resolve(DateTime now)
    {
        if (Time is not { } time)
            return Day <= DateOnly.FromDateTime(now) ? null : throw new OrderRejectedException("Indicá la hora del encargo.");
        var promised = Day.ToDateTime(time);
        // A time of today that already passed is after midnight, unless that is half a day away.
        return Day == DateOnly.FromDateTime(now) && promised < now && promised.AddDays(1) - now < TimeSpan.FromHours(12) ? promised.AddDays(1) : promised;
    }
}
