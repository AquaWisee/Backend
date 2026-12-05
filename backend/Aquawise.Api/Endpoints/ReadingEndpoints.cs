using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Readings;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

public enum SeriesBucket { Raw, Minute, Hour, Day }

public enum ConsumptionPeriod { Today, Week, Month }

public sealed record LatestReadings(IReadOnlyList<ReadingDto> Readings, DateTimeOffset AsOf);

public sealed record FlowPoint(DateTimeOffset T, decimal Liters, decimal AvgFlowLpm, decimal MaxFlowLpm);

public sealed record FlowSeries(Guid ZoneId, DateTimeOffset From, DateTimeOffset To, SeriesBucket Bucket,
    IReadOnlyList<FlowPoint> Points);

public sealed record TankPoint(DateTimeOffset T, decimal LevelPct, decimal? VolumeLiters);

public sealed record PumpPoint(DateTimeOffset T, decimal AvgAmps, int RunningSeconds);

/// <summary>Points are <see cref="TankPoint"/> for a TANK and <see cref="PumpPoint"/> for a PUMP (contract §4).</summary>
public sealed record EquipmentSeries(Guid EquipmentId, EquipmentType EquipmentType, DateTimeOffset From,
    DateTimeOffset To, SeriesBucket Bucket, IReadOnlyList<object> Points);

public sealed record ZoneConsumption(Guid ZoneId, ConsumptionPeriod Period, DateTimeOffset From, DateTimeOffset To,
    decimal Liters, decimal CubicMeters, decimal? EstimatedCostPhp, decimal CurrentFlowLpm,
    DateTimeOffset? LastReadingAt);

/// <summary>Contract §4 Readings (F2 tiles and charts, F4 tank/pump, FR-9 consumption).</summary>
public static class ReadingEndpoints
{
    private static readonly TimeSpan DefaultRange = TimeSpan.FromHours(2);
    private static readonly TimeSpan MaxRaw = TimeSpan.FromHours(6);
    private static readonly TimeSpan MaxMinute = TimeSpan.FromHours(48);
    private static readonly TimeSpan MaxHour = TimeSpan.FromDays(14);
    private static readonly TimeSpan MaxRange = TimeSpan.FromDays(90);

    public static void MapReadingEndpoints(this RouteGroupBuilder api)
    {
        var zones = api.MapGroup("/zones").WithTags("Readings").RequireAuthorization();
        var equipment = api.MapGroup("/equipment").WithTags("Readings").RequireAuthorization();

        zones.MapGet("/{id:guid}/readings/latest", async (Guid id, AquawiseDbContext db, ICurrentUser cu,
            SettingsService settings, CancellationToken ct) =>
        {
            if (await db.ReadableZoneAsync(cu, id, ct) is null) return ApiError.NotFound("Zone").ToResult();
            var now = DateTimeOffset.UtcNow;
            var readings = await ReadingMapping.LatestAsync(db, db.SensorChannels.Where(c => c.ZoneId == id),
                await StaleBeforeAsync(settings, now, ct), ct);
            return Results.Ok(new LatestReadings(readings, now));
        }).WithSummary("Latest reading of each sensor in a zone (zone tiles, mobile Readings)");

        equipment.MapGet("/{id:guid}/readings/latest", async (Guid id, AquawiseDbContext db, ICurrentUser cu,
            SettingsService settings, CancellationToken ct) =>
        {
            if (await db.ReadableEquipmentAsync(cu, id, ct) is null) return ApiError.NotFound("Equipment").ToResult();
            var now = DateTimeOffset.UtcNow;
            var readings = await ReadingMapping.LatestAsync(db, db.SensorChannels.Where(c => c.EquipmentId == id),
                await StaleBeforeAsync(settings, now, ct), ct);
            return Results.Ok(new LatestReadings(readings, now));
        }).WithSummary("Latest reading of each sensor on equipment (tank gauge, pump card)");

        zones.MapGet("/{id:guid}/readings", async (Guid id, DateTimeOffset? from, DateTimeOffset? to, string? bucket,
            AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            var zone = await db.ReadableZoneAsync(cu, id, ct);
            if (zone is null) return ApiError.NotFound("Zone").ToResult();
            var range = ParseRange(from, to, bucket);
            if (!range.Ok) return range.Error!.ToResult();
            var (f, t, b) = range.Value;
            var tz = await FacilityZoneAsync(db, zone.FacilityId, ct);
            return Results.Ok(new FlowSeries(id, f, t, b, await FlowPointsAsync(db, id, f, t, b, tz, ct)));
        }).WithSummary("Zone flow series (flow charts, 2-hour leak chart)");

        equipment.MapGet("/{id:guid}/readings", async (Guid id, DateTimeOffset? from, DateTimeOffset? to,
            string? bucket, AquawiseDbContext db, ICurrentUser cu, SettingsService settings, CancellationToken ct) =>
        {
            var eq = await db.ReadableEquipmentAsync(cu, id, ct);
            if (eq is null) return ApiError.NotFound("Equipment").ToResult();
            if (eq.Type is not (EquipmentType.Tank or EquipmentType.Pump))
                return ApiError.BadRequest("NO_SERIES",
                    "Only TANK and PUMP equipment have a series; use the zone's readings for flow.").ToResult();
            var range = ParseRange(from, to, bucket);
            if (!range.Ok) return range.Error!.ToResult();
            var (f, t, b) = range.Value;
            var tz = await FacilityZoneAsync(db, eq.FacilityId, ct);
            var intervalS = (int)SettingsService.Number(await settings.AllAsync(ct), "telemetry_interval_s", 5);
            IReadOnlyList<object> points = eq.Type == EquipmentType.Tank
                ? await TankPointsAsync(db, id, f, t, b, tz, ct)
                : await PumpPointsAsync(db, id, eq.PumpRunningAmps ?? EquipmentEndpoints.DefaultPumpRunningAmps,
                    intervalS, f, t, b, tz, ct);
            return Results.Ok(new EquipmentSeries(id, eq.Type, f, t, b, points));
        }).WithSummary("Tank level or pump current series (24-hour tank chart, pump chart)");

        zones.MapGet("/{id:guid}/consumption", async (Guid id, string? period, AquawiseDbContext db, ICurrentUser cu,
            CancellationToken ct) =>
        {
            var zone = await db.ReadableZoneAsync(cu, id, ct);
            if (zone is null) return ApiError.NotFound("Zone").ToResult();
            if (!ApiEnum.TryParse<ConsumptionPeriod>(period, out var p))
                return ApiError.Validation("period", ApiEnum.Allowed<ConsumptionPeriod>()).ToResult();
            var per = p ?? ConsumptionPeriod.Today;

            var tz = LocalTime.Zone(await FacilityZoneAsync(db, zone.FacilityId, ct));
            var now = DateTimeOffset.UtcNow;
            var (fromDate, toDate) = PeriodDates(per, LocalTime.Date(now, tz));
            var total = await ConsumptionQueries.TotalAsync(db, zone.FacilityId, [id], fromDate, toDate, ct);
            var latest = await LatestFlowAsync(db, id, ct);

            return Results.Ok(new ZoneConsumption(id, per, LocalTime.StartOfDay(fromDate, tz),
                LocalTime.StartOfDay(toDate.AddDays(1), tz), total.Liters, Math.Round(total.Liters / 1000m, 3),
                total.EstimatedCostPhp, latest?.FlowLpm ?? 0m, latest?.DeviceTs));
        }).WithSummary("Zone consumption and estimated cost for TODAY, WEEK (from Monday) or MONTH");
    }

    // ------------------------------------------------------------------ helpers shared with the dashboard
    public static async Task<DateTimeOffset> StaleBeforeAsync(SettingsService settings, DateTimeOffset now,
        CancellationToken ct) =>
        now.AddSeconds((double)-SettingsService.Number(await settings.AllAsync(ct), "channel_stale_after_s", 60));

    public static Task<string> FacilityZoneAsync(AquawiseDbContext db, Guid facilityId, CancellationToken ct) =>
        db.Facilities.AsNoTracking().Where(f => f.Id == facilityId).Select(f => f.TimeZone).SingleAsync(ct);

    /// <summary>Local dates [from, to] of a period. WEEK starts on Monday.</summary>
    public static (DateOnly From, DateOnly To) PeriodDates(ConsumptionPeriod period, DateOnly today) => period switch
    {
        ConsumptionPeriod.Week => (today.AddDays(-(((int)today.DayOfWeek + 6) % 7)), today),
        ConsumptionPeriod.Month => (new DateOnly(today.Year, today.Month, 1), today),
        _ => (today, today),
    };

    public sealed record LatestFlow(decimal? FlowLpm, DateTimeOffset DeviceTs);

    public static Task<LatestFlow?> LatestFlowAsync(AquawiseDbContext db, Guid zoneId, CancellationToken ct)
    {
        var flowChannels = db.SensorChannels
            .Where(c => c.ZoneId == zoneId && c.Type == ChannelType.Flow && c.DeletedAt == null)
            .Select(c => c.Id);
        return db.SensorReadings.AsNoTracking()
            .Where(r => flowChannels.Contains(r.ChannelId))
            .OrderByDescending(r => r.DeviceTs)
            .Select(r => new LatestFlow(r.FlowLpm, r.DeviceTs))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Validates from/to/bucket (contract §4): default the last 2 hours; no bucket → MINUTE up
    /// to 6 h, HOUR up to 14 days, DAY beyond; RAW ≤ 6 h, MINUTE ≤ 48 h, any range ≤ 90 days.
    /// </summary>
    public static Result<(DateTimeOffset From, DateTimeOffset To, SeriesBucket Bucket)> ParseRange(
        DateTimeOffset? from, DateTimeOffset? to, string? bucket)
    {
        if (!ApiEnum.TryParse<SeriesBucket>(bucket, out var b))
            return ApiError.Validation("bucket", ApiEnum.Allowed<SeriesBucket>());
        var t = (to ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var f = (from ?? t - DefaultRange).ToUniversalTime();
        if (f >= t) return ApiError.Validation("from", "Must be before to.");

        var span = t - f;
        var chosen = b ?? (span <= MaxRaw ? SeriesBucket.Minute : span <= MaxHour ? SeriesBucket.Hour : SeriesBucket.Day);
        var tooLarge = span > MaxRange
                       || (chosen == SeriesBucket.Raw && span > MaxRaw)
                       || (chosen == SeriesBucket.Minute && span > MaxMinute);
        if (tooLarge)
            return ApiError.BadRequest("RANGE_TOO_LARGE",
                "The range is too long for this bucket. RAW allows 6 h, MINUTE 48 h, and any range at most 90 days.");
        return (f, t, chosen);
    }

    // SQL bucket expressions: constants only, never user input.
    private static string BucketExpr(SeriesBucket b) => b switch
    {
        SeriesBucket.Minute => "date_trunc('minute', r.device_ts AT TIME ZONE 'UTC') AT TIME ZONE 'UTC'",
        SeriesBucket.Hour => "date_trunc('hour', r.device_ts AT TIME ZONE 'UTC') AT TIME ZONE 'UTC'",
        SeriesBucket.Day => "date_trunc('day', r.device_ts AT TIME ZONE @tz) AT TIME ZONE @tz",
        _ => "r.device_ts",
    };

    public static async Task<List<FlowPoint>> FlowPointsAsync(AquawiseDbContext db, Guid zoneId, DateTimeOffset from,
        DateTimeOffset to, SeriesBucket bucket, string timeZone, CancellationToken ct)
    {
        const string flowReadings = """
            FROM sensor_readings r
            JOIN sensor_channels c ON c.id = r.channel_id AND c.type = 'FLOW'
            WHERE r.zone_id = @zone AND r.device_ts >= @from AND r.device_ts < @to
            """;
        switch (bucket)
        {
            case SeriesBucket.Raw:
                return await db.QueryAsync($"""
                    SELECT r.device_ts, r.value, COALESCE(r.flow_lpm, 0), COALESCE(r.flow_lpm, 0)
                    {flowReadings}
                    ORDER BY r.device_ts
                    """, r => new FlowPoint(r.GetFieldValue<DateTimeOffset>(0), r.GetDecimal(1), r.GetDecimal(2),
                    r.GetDecimal(3)), ct, ("zone", zoneId), ("from", from), ("to", to));

            case SeriesBucket.Minute:
                return await db.QueryAsync($"""
                    SELECT {BucketExpr(bucket)} AS t, SUM(r.value), ROUND(AVG(COALESCE(r.flow_lpm, 0)), 3),
                           MAX(COALESCE(r.flow_lpm, 0))
                    {flowReadings}
                    GROUP BY 1 ORDER BY 1
                    """, r => new FlowPoint(r.GetFieldValue<DateTimeOffset>(0), r.GetDecimal(1), r.GetDecimal(2),
                    r.GetDecimal(3)), ct, ("zone", zoneId), ("from", from), ("to", to));

            case SeriesBucket.Hour:
                // Roll-up: average L/min over the hour = liters / 60.
                return await db.QueryAsync("""
                    SELECT bucket_start, liters, ROUND(liters / 60, 3), max_flow_lpm
                    FROM consumption_hourly
                    WHERE zone_id = @zone AND bucket_start >= @from AND bucket_start < @to
                    ORDER BY bucket_start
                    """, r => new FlowPoint(r.GetFieldValue<DateTimeOffset>(0), r.GetDecimal(1), r.GetDecimal(2),
                    r.GetDecimal(3)), ct, ("zone", zoneId), ("from", LocalTime.StartOfHourUtc(from)), ("to", to));

            default:
            {
                var tz = LocalTime.Zone(timeZone);
                var rows = await db.QueryAsync("""
                    SELECT bucket_date, liters, ROUND(liters / 1440, 3), max_flow_lpm
                    FROM consumption_daily
                    WHERE zone_id = @zone AND bucket_date BETWEEN @from AND @to
                    ORDER BY bucket_date
                    """, r => (Day: r.GetFieldValue<DateOnly>(0), Liters: r.GetDecimal(1), Avg: r.GetDecimal(2),
                    Max: r.GetDecimal(3)), ct,
                    ("zone", zoneId), ("from", LocalTime.Date(from, tz)), ("to", LocalTime.Date(to, tz)));
                return rows.Select(x => new FlowPoint(LocalTime.StartOfDay(x.Day, tz), x.Liters, x.Avg, x.Max)).ToList();
            }
        }
    }

    private static Task<List<TankPoint>> TankPointsAsync(AquawiseDbContext db, Guid equipmentId,
        DateTimeOffset from, DateTimeOffset to, SeriesBucket bucket, string timeZone, CancellationToken ct) =>
        db.QueryAsync(bucket == SeriesBucket.Raw
                ? $"""
                  SELECT r.device_ts, r.value, r.volume_liters
                  {EquipmentReadings("TANK_LEVEL")}
                  ORDER BY r.device_ts
                  """
                : $"""
                  SELECT {BucketExpr(bucket)} AS t, ROUND(AVG(r.value), 2), ROUND(AVG(r.volume_liters), 2)
                  {EquipmentReadings("TANK_LEVEL")}
                  GROUP BY 1 ORDER BY 1
                  """,
            r => new TankPoint(r.GetFieldValue<DateTimeOffset>(0), r.GetDecimal(1), r.Nullable<decimal>(2)), ct,
            [("equipment", equipmentId), ("from", from), ("to", to), .. TzArg(bucket, timeZone)]);

    private static Task<List<PumpPoint>> PumpPointsAsync(AquawiseDbContext db, Guid equipmentId,
        decimal runningAmps, int intervalS, DateTimeOffset from, DateTimeOffset to, SeriesBucket bucket,
        string timeZone, CancellationToken ct) =>
        db.QueryAsync(bucket == SeriesBucket.Raw
                ? $"""
                  SELECT r.device_ts, r.value, CASE WHEN r.value >= @amps THEN @interval ELSE 0 END
                  {EquipmentReadings("PUMP_CURRENT")}
                  ORDER BY r.device_ts
                  """
                : $"""
                  SELECT {BucketExpr(bucket)} AS t, ROUND(AVG(r.value), 3),
                         SUM(CASE WHEN r.value >= @amps THEN @interval ELSE 0 END)::int
                  {EquipmentReadings("PUMP_CURRENT")}
                  GROUP BY 1 ORDER BY 1
                  """,
            r => new PumpPoint(r.GetFieldValue<DateTimeOffset>(0), r.GetDecimal(1), r.GetFieldValue<int>(2)), ct,
            [("equipment", equipmentId), ("from", from), ("to", to), ("amps", runningAmps), ("interval", intervalS),
             .. TzArg(bucket, timeZone)]);

    // @tz is referenced only by the DAY bucket expression.
    private static (string, object?)[] TzArg(SeriesBucket bucket, string timeZone) =>
        bucket == SeriesBucket.Day ? [("tz", timeZone)] : [];

    private static string EquipmentReadings(string channelType) => $"""
        FROM sensor_readings r
        JOIN sensor_channels c ON c.id = r.channel_id AND c.type = '{channelType}'
        WHERE r.equipment_id = @equipment AND r.device_ts >= @from AND r.device_ts < @to
        """;
}
