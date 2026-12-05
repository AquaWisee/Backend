namespace Aquawise.Api.Common;

/// <summary>
/// Facility-local dates and times. Everything is stored in UTC; "today", daily roll-ups
/// (REVIEW R17) and quiet hours use the facility's time zone (Asia/Manila on the rig).
/// </summary>
public static class LocalTime
{
    private static readonly TimeZoneInfo Manila =
        TimeZoneInfo.TryFindSystemTimeZoneById("Asia/Manila", out var tz)
            ? tz
            : TimeZoneInfo.CreateCustomTimeZone("Asia/Manila", TimeSpan.FromHours(8), "Asia/Manila", "PHT");

    /// <summary>The IANA zone, or Asia/Manila when the id is unknown on this machine.</summary>
    public static TimeZoneInfo Zone(string? id) =>
        id is not null && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var tz) ? tz : Manila;

    public static DateTime Local(DateTimeOffset utc, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(utc, tz).DateTime;

    public static DateOnly Date(DateTimeOffset utc, TimeZoneInfo tz) => DateOnly.FromDateTime(Local(utc, tz));

    /// <summary>Local midnight at the start of <paramref name="date"/>, as a UTC instant.</summary>
    public static DateTimeOffset StartOfDay(DateOnly date, TimeZoneInfo tz) =>
        new(TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified), tz), TimeSpan.Zero);

    public static DateTimeOffset StartOfHourUtc(DateTimeOffset ts)
    {
        var u = ts.UtcDateTime;
        return new DateTimeOffset(u.Year, u.Month, u.Day, u.Hour, 0, 0, TimeSpan.Zero);
    }

    /// <summary>
    /// True when <paramref name="t"/> is inside [start, end). start after end means the
    /// window crosses midnight (22:00 → 06:00). Null start/end: the zone has no quiet hours.
    /// </summary>
    public static bool InQuietHours(TimeOnly t, TimeOnly? start, TimeOnly? end)
    {
        if (start is not { } s || end is not { } e || s == e) return false;
        return s < e ? t >= s && t < e : t >= s || t < e;
    }
}
