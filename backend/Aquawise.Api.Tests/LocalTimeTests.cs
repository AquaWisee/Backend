using Aquawise.Api.Common;
using Aquawise.Api.Endpoints;

namespace Aquawise.Api.Tests;

public class LocalTimeTests
{
    private static readonly TimeZoneInfo Manila = LocalTime.Zone("Asia/Manila");

    [Fact]
    public void Daily_bucket_is_the_Manila_date_not_the_UTC_date()
    {
        // 16:30 UTC on Dec 1 is 00:30 on Dec 2 in Manila (REVIEW R17).
        var ts = new DateTimeOffset(2026, 12, 1, 16, 30, 0, TimeSpan.Zero);
        Assert.Equal(new DateOnly(2026, 12, 2), LocalTime.Date(ts, Manila));
    }

    [Fact]
    public void Local_midnight_is_16_00_UTC_the_day_before() =>
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 16, 0, 0, TimeSpan.Zero),
            LocalTime.StartOfDay(new DateOnly(2026, 12, 2), Manila));

    [Fact]
    public void Hour_bucket_truncates_in_UTC() =>
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 6, 0, 0, TimeSpan.Zero),
            LocalTime.StartOfHourUtc(new DateTimeOffset(2026, 12, 2, 14, 59, 59, TimeSpan.FromHours(8))));

    [Theory]
    [InlineData("23:00", true)]
    [InlineData("22:00", true)]
    [InlineData("02:30", true)]
    [InlineData("06:00", false)]
    [InlineData("12:00", false)]
    [InlineData("21:59", false)]
    public void Quiet_hours_wrap_past_midnight(string time, bool inside) =>
        Assert.Equal(inside, LocalTime.InQuietHours(TimeOnly.Parse(time), new TimeOnly(22, 0), new TimeOnly(6, 0)));

    [Fact]
    public void Quiet_hours_within_one_day()
    {
        Assert.True(LocalTime.InQuietHours(new TimeOnly(13, 0), new TimeOnly(12, 0), new TimeOnly(14, 0)));
        Assert.False(LocalTime.InQuietHours(new TimeOnly(14, 0), new TimeOnly(12, 0), new TimeOnly(14, 0)));
        Assert.False(LocalTime.InQuietHours(new TimeOnly(13, 0), null, null));
    }

    [Fact]
    public void Week_starts_on_Monday_and_month_on_the_first()
    {
        var friday = new DateOnly(2026, 12, 4);
        Assert.Equal((new DateOnly(2026, 11, 30), friday), ReadingEndpoints.PeriodDates(ConsumptionPeriod.Week, friday));
        Assert.Equal((new DateOnly(2026, 12, 1), friday), ReadingEndpoints.PeriodDates(ConsumptionPeriod.Month, friday));
        var monday = new DateOnly(2026, 11, 30);
        Assert.Equal((monday, monday), ReadingEndpoints.PeriodDates(ConsumptionPeriod.Week, monday));
    }

    // ------------------------------------------------------------------ chart ranges (contract §4)
    private static readonly DateTimeOffset To = new(2026, 12, 2, 6, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(2, SeriesBucket.Minute)]
    [InlineData(6, SeriesBucket.Minute)]
    [InlineData(7, SeriesBucket.Hour)]
    [InlineData(14 * 24, SeriesBucket.Hour)]
    [InlineData(15 * 24, SeriesBucket.Day)]
    public void Server_picks_a_bucket_from_the_range(int hours, SeriesBucket expected)
    {
        var r = ReadingEndpoints.ParseRange(To.AddHours(-hours), To, null);
        Assert.True(r.Ok);
        Assert.Equal(expected, r.Value.Bucket);
    }

    [Theory]
    [InlineData("RAW", 7)]
    [InlineData("MINUTE", 49)]
    [InlineData("DAY", 91 * 24)]
    public void Too_long_a_range_for_the_bucket_is_refused(string bucket, int hours)
    {
        var r = ReadingEndpoints.ParseRange(To.AddHours(-hours), To, bucket);
        Assert.Equal("RANGE_TOO_LARGE", r.Error?.Code);
    }

    [Fact]
    public void From_after_to_is_a_validation_error() =>
        Assert.Equal("VALIDATION_FAILED", ReadingEndpoints.ParseRange(To, To.AddHours(-1), null).Error?.Code);
}
