using Aquawise.Api.Alerts;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Monitoring.Rules;
using Aquawise.Api.Readings;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

public sealed record DashboardTotals(decimal TodayLiters, decimal MonthLiters, decimal? TodayCostPhp,
    decimal? MonthCostPhp, decimal? RatePerM3);

public sealed record ZoneTile(ZoneRef Zone, decimal? FlowLpm, decimal TodayLiters, DateTimeOffset? LastReadingAt,
    bool Stale, bool QuietHoursActive, int OpenAlerts);

public sealed record TankTile(EquipmentRef Equipment, decimal? LevelPct, decimal? VolumeLiters,
    decimal? CapacityLiters, TankState? State, DateTimeOffset? LastReadingAt, bool Stale);

public sealed record PumpTile(EquipmentRef Equipment, PumpStatus Status, decimal? Amps, int RunSecondsToday,
    DateTimeOffset? RunningSince, DateTimeOffset? LastReadingAt);

public sealed record DeviceTile(Guid Id, string DeviceCode, string Name, DeviceStatus Status,
    DateTimeOffset? LastSeenAt, short? Rssi, IReadOnlyList<string> StaleChannels);

public sealed record AlertCounts(int Open, int High, int Medium, int Low);

/// <summary>FR-2.1: the whole first screen in one call. Live events (contract §7) keep it current afterwards.</summary>
public sealed record DashboardDto(Guid FacilityId, string TimeZone, DateTimeOffset AsOf, DashboardTotals Totals,
    IReadOnlyList<ZoneTile> Zones, IReadOnlyList<TankTile> Tanks, IReadOnlyList<PumpTile> Pumps,
    IReadOnlyList<DeviceTile> Devices, AlertCounts Alerts, IReadOnlyList<SuspectedLeakZone> SuspectedLeaks,
    IReadOnlyList<Aquawise.Api.WorkOrders.WorkOrderSummary> RecentWorkOrders);

public static class DashboardEndpoints
{
    public static void MapDashboardEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/facilities/{id:guid}/dashboard", async (Guid id, AquawiseDbContext db, ICurrentUser cu,
            SettingsService settings, CancellationToken ct) =>
        {
            if (!await db.CanSeeFacilityAsync(cu, id, ct)) return ApiError.NotFound("Facility").ToResult();
            return Results.Ok(await BuildAsync(db, settings, id, ct));
        }).WithTags("Dashboard").RequireAuthorization(Policies.WebStaff)
          .WithSummary("Dashboard: consumption, cost, zone flow, tank, pump, devices, alerts, suspected leaks");
    }

    private static async Task<DashboardDto> BuildAsync(AquawiseDbContext db, SettingsService settings, Guid facilityId,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var tzId = await ReadingEndpoints.FacilityZoneAsync(db, facilityId, ct);
        var tz = LocalTime.Zone(tzId);
        var today = LocalTime.Date(now, tz);
        var staleBefore = await ReadingEndpoints.StaleBeforeAsync(settings, now, ct);

        var zones = await db.Zones.AsNoTracking()
            .Where(z => z.FacilityId == facilityId && z.DeletedAt == null && z.Status == RecordStatus.Active)
            .OrderBy(z => z.Code).ToListAsync(ct);
        var zoneIds = zones.Select(z => z.Id).ToArray();
        var equipment = await db.Equipment.AsNoTracking()
            .Where(e => e.FacilityId == facilityId && e.DeletedAt == null &&
                        (e.Type == EquipmentType.Tank || e.Type == EquipmentType.Pump))
            .OrderBy(e => e.Code).ToListAsync(ct);

        var latest = await ReadingMapping.LatestAsync(db,
            db.SensorChannels.Where(c => c.Device.FacilityId == facilityId), staleBefore, ct);

        // ---- consumption and cost (FR-2.1, FR-9)
        var todayByZone = await db.ConsumptionDaily.AsNoTracking()
            .Where(d => zoneIds.Contains(d.ZoneId) && d.BucketDate == today)
            .ToDictionaryAsync(d => d.ZoneId, d => d.Liters, ct);
        var rate = await ConsumptionQueries.RateOnAsync(db, facilityId, today, ct);
        var todayTotal = await ConsumptionQueries.TotalAsync(db, facilityId, zoneIds, today, today, ct);
        var (monthFrom, _) = ReadingEndpoints.PeriodDates(ConsumptionPeriod.Month, today);
        var monthTotal = await ConsumptionQueries.TotalAsync(db, facilityId, zoneIds, monthFrom, today, ct);

        // ---- alerts
        var open = await db.Alerts.AsNoTracking()
            .Where(a => a.FacilityId == facilityId && Alert.OpenStatuses.Contains(a.Status))
            .Select(a => new { a.Severity, a.ZoneId })
            .ToListAsync(ct);

        // ---- zone tiles (FR-2.2, FR-2.3)
        var localNow = TimeOnly.FromDateTime(LocalTime.Local(now, tz));
        var zoneTiles = zones.Select(z =>
        {
            var flow = latest.Where(r => r.ZoneId == z.Id && r.ChannelType == ChannelType.Flow)
                .OrderByDescending(r => r.DeviceTs).FirstOrDefault();
            return new ZoneTile(new ZoneRef(z.Id, z.Code, z.Name, z.LocationDescription), flow?.Value,
                todayByZone.GetValueOrDefault(z.Id), flow?.DeviceTs, flow is null || flow.Stale,
                LocalTime.InQuietHours(localNow, z.QuietHoursStart, z.QuietHoursEnd),
                open.Count(a => a.ZoneId == z.Id));
        }).ToList();

        // ---- tank gauge (FR-4.2)
        var lowCrit = await db.MonitoringRules.AsNoTracking()
            .Where(r => r.TargetType == RuleTarget.Equipment &&
                        (r.Rule == AlertType.LowTank || r.Rule == AlertType.CriticalTank))
            .Select(r => new { r.TargetId, r.Rule, r.Params })
            .ToListAsync(ct);
        var tanks = equipment.Where(e => e.Type == EquipmentType.Tank).Select(e =>
        {
            var level = latest.FirstOrDefault(r => r.EquipmentId == e.Id && r.ChannelType == ChannelType.TankLevel);
            decimal Threshold(AlertType t, decimal fallback) =>
                lowCrit.Where(r => r.TargetId == e.Id && r.Rule == t)
                    .Select(r => RuleParams.FromDb(r.Params).LevelPct).FirstOrDefault() ?? fallback;
            return new TankTile(Ref(e), level?.Value, level?.VolumeLiters, e.TankCapacityLiters,
                level is null ? null : RuleEvaluators.TankStateOf(level.Value,
                    Threshold(AlertType.LowTank, RuleDefaults.LowTankPct),
                    Threshold(AlertType.CriticalTank, RuleDefaults.CriticalTankPct)),
                level?.DeviceTs, level is null || level.Stale);
        }).ToList();

        // ---- pump card (FR-4.4, FR-4.7)
        var dayStart = LocalTime.StartOfDay(today, tz);
        var pumps = new List<PumpTile>();
        foreach (var e in equipment.Where(e => e.Type == EquipmentType.Pump))
        {
            var amps = latest.FirstOrDefault(r => r.EquipmentId == e.Id && r.ChannelType == ChannelType.PumpCurrent);
            var openRun = await db.PumpRuns.AsNoTracking()
                .Where(p => p.EquipmentId == e.Id && p.StoppedAt == null)
                .Select(p => (DateTimeOffset?)p.StartedAt).FirstOrDefaultAsync(ct);
            var runSeconds = await db.QuerySingleAsync("""
                SELECT COALESCE(SUM(EXTRACT(EPOCH FROM (LEAST(COALESCE(stopped_at, @now), @now)
                                                      - GREATEST(started_at, @dayStart)))), 0)::int
                FROM pump_runs
                WHERE equipment_id = @pump AND COALESCE(stopped_at, @now) > @dayStart AND started_at < @now
                """, r => r.GetInt32(0), ct, ("pump", e.Id), ("now", now), ("dayStart", dayStart));
            var status = amps is null || amps.Stale ? PumpStatus.Unknown
                : openRun is not null ? PumpStatus.Running : PumpStatus.Stopped;
            pumps.Add(new PumpTile(Ref(e), status, amps?.Value, runSeconds, openRun, amps?.DeviceTs));
        }

        // ---- device strip (FR-1.12, FR-2.3)
        var devices = await db.Devices.AsNoTracking()
            .Where(d => d.FacilityId == facilityId && d.DeletedAt == null)
            .OrderBy(d => d.DeviceCode)
            .Select(d => new DeviceTile(d.Id, d.DeviceCode, d.Name, d.Status, d.LastSeenAt, d.Rssi,
                d.Channels.Where(c => c.DeletedAt == null && c.Status == RecordStatus.Active &&
                                      c.Health == ChannelHealth.Stale)
                    .OrderBy(c => c.ChannelKey).Select(c => c.ChannelKey).ToList()))
            .ToListAsync(ct);

        return new DashboardDto(facilityId, tzId, now,
            new DashboardTotals(todayTotal.Liters, monthTotal.Liters, todayTotal.EstimatedCostPhp,
                monthTotal.EstimatedCostPhp, rate),
            zoneTiles, tanks, pumps, devices,
            new AlertCounts(open.Count, open.Count(a => a.Severity == AlertSeverity.High),
                open.Count(a => a.Severity == AlertSeverity.Medium), open.Count(a => a.Severity == AlertSeverity.Low)),
            await AlertEndpoints.SuspectedLeaksAsync(db, facilityId, ct),
            await db.WorkOrders.AsNoTracking().Where(w => w.FacilityId == facilityId)
                .OrderByDescending(w => w.UpdatedAt).Take(5)
                .Select(Aquawise.Api.WorkOrders.WorkOrderProjections.ToSummary).ToListAsync(ct));
    }

    private static EquipmentRef Ref(Equipment e) => new(e.Id, e.Code, e.Name, e.Type);
}
