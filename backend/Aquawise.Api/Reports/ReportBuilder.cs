using System.Globalization;
using Aquawise.Api.Alerts;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Endpoints;
using Aquawise.Api.Readings;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Reports;

/// <summary>
/// FR-9.6 report contents. Figures come from the same queries as the analytics screens
/// (consumption_daily, alerts, work orders, accuracy tests), so a report matches what
/// the dashboard showed for that period (US-07).
/// </summary>
public sealed class ReportBuilder(AquawiseDbContext db, SettingsService settings)
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public async Task<ReportDocument> BuildAsync(ReportType type, Facility facility, DateOnly from, DateOnly to,
        string requestedBy, CancellationToken ct)
    {
        var tz = LocalTime.Zone(facility.TimeZone);
        var start = LocalTime.StartOfDay(from, tz);
        var end = LocalTime.StartOfDay(to.AddDays(1), tz);
        var ctx = new Ctx(facility, from, to, tz, start, end);

        var (title, notes, tables) = type switch
        {
            ReportType.WaterConsumption => await ConsumptionAsync(ctx, ct),
            ReportType.EstimatedCost => await CostAsync(ctx, ct),
            ReportType.SuspectedLeak => await LeaksAsync(ctx, ct),
            ReportType.TankLevel => await TanksAsync(ctx, ct),
            ReportType.SensorAccuracy => await AccuracyAsync(ctx, ct),
            _ => await MaintenanceAsync(ctx, ct),
        };
        return new ReportDocument(title, facility.Name, from, to,
            Time(DateTimeOffset.UtcNow, tz) + " " + facility.TimeZone, requestedBy, notes, tables);
    }

    private sealed record Ctx(Facility Facility, DateOnly From, DateOnly To, TimeZoneInfo Tz, DateTimeOffset Start,
        DateTimeOffset End);

    // ------------------------------------------------------------------ WATER_CONSUMPTION
    private async Task<(string, List<string>, List<ReportTable>)> ConsumptionAsync(Ctx c, CancellationToken ct)
    {
        var rows = await ConsumptionQueries.DailyAsync(db, c.Facility.Id, c.From, c.To, ct);
        var zones = await ZonesAsync(c, ct);
        var total = rows.Sum(r => r.Liters);

        var perZone = zones.Select(z =>
        {
            var liters = rows.Where(r => r.ZoneId == z.Id).Sum(r => r.Liters);
            return Row(z.Name, N(liters), N(liters / 1000m), total == 0 ? "0" : N(Math.Round(liters / total * 100, 1)),
                N(rows.Where(r => r.ZoneId == z.Id).Select(r => r.MaxFlowLpm).DefaultIfEmpty(0).Max()));
        }).Append(Row("Total", N(total), N(total / 1000m), total == 0 ? "0" : "100", "")).ToList();

        var perDay = Days(c).Select(d =>
            Row([D(d), .. zones.Select(z => N(rows.Where(r => r.Date == d && r.ZoneId == z.Id).Sum(r => r.Liters))),
                N(rows.Where(r => r.Date == d).Sum(r => r.Liters))])).ToList();

        return ("Water Consumption Report", ["Liters measured by the zone flow sensors, by facility-local day."],
        [
            new("Per zone", ["Zone", "Liters", "m³", "Share %", "Peak flow L/min"], perZone),
            new("Per day (liters)", ["Date", .. zones.Select(z => z.Name), "Total"], perDay),
        ]);
    }

    // ------------------------------------------------------------------ ESTIMATED_COST
    private async Task<(string, List<string>, List<ReportTable>)> CostAsync(Ctx c, CancellationToken ct)
    {
        var rows = await ConsumptionQueries.DailyAsync(db, c.Facility.Id, c.From, c.To, ct);
        var zones = await ZonesAsync(c, ct);
        var rates = await db.WaterRates.AsNoTracking().Where(w => w.FacilityId == c.Facility.Id && w.EffectiveFrom <= c.To)
            .OrderBy(w => w.EffectiveFrom).ToListAsync(ct);
        decimal? RateOn(DateOnly d) => rates.LastOrDefault(r => r.EffectiveFrom <= d)?.RatePerM3;

        var perDay = Days(c).Select(d =>
        {
            var liters = rows.Where(r => r.Date == d).Sum(r => r.Liters);
            var rate = RateOn(d);
            return Row(D(d), N(liters), rate is { } r ? N(r) : "Rate not set", Money(ConsumptionQueries.Cost(liters, rate)));
        }).ToList();
        var perZone = zones.Select(z =>
        {
            var mine = rows.Where(r => r.ZoneId == z.Id).ToList();
            return Row(z.Name, N(mine.Sum(r => r.Liters)), Money(ConsumptionQueries.SumCost(mine)));
        }).Append(Row("Total", N(rows.Sum(r => r.Liters)), Money(ConsumptionQueries.SumCost(rows)))).ToList();

        return ("Estimated Cost Report", [CostEndpoints.EstimateNotice, "Each day is priced at the water rate in effect that day."],
        [
            new("Per zone", ["Zone", "Liters", "Estimated cost (PHP)"], perZone),
            new("Per day", ["Date", "Liters", "Rate (PHP/m³)", "Estimated cost (PHP)"], perDay),
            new("Water rates", ["Effective from", "Rate (PHP/m³)", "Note"],
                rates.Select(r => Row(D(r.EffectiveFrom), N(r.RatePerM3), r.Note ?? "")).ToList()),
        ]);
    }

    // ------------------------------------------------------------------ SUSPECTED_LEAK
    private async Task<(string, List<string>, List<ReportTable>)> LeaksAsync(Ctx c, CancellationToken ct)
    {
        var alerts = await AlertsAsync(c, AlertProjections.LeakTypes, ct);
        var rates = await db.WaterRates.AsNoTracking().Where(w => w.FacilityId == c.Facility.Id)
            .OrderBy(w => w.EffectiveFrom).ToListAsync(ct);
        var rows = alerts.Select(a =>
        {
            var rate = rates.LastOrDefault(r => r.EffectiveFrom <= LocalTime.Date(a.StartedAt, c.Tz))?.RatePerM3;
            return Row(a.AlertNo, Label(a.Type), a.Zone ?? "", a.Equipment ?? "", Time(a.StartedAt, c.Tz),
                N(Math.Round((decimal)((a.ClosedAt ?? a.LastSeenAt) - a.StartedAt).TotalMinutes, 0)),
                a.Liters is { } l ? N(l) : "", a.Liters is { } l2 ? Money(ConsumptionQueries.Cost(l2, rate)) : "",
                a.OccurrenceCount.ToString(Inv), Label(a.Status), a.WoNo ?? "");
        }).ToList();
        var byZone = alerts.GroupBy(a => a.Zone ?? "(no zone)").OrderByDescending(g => g.Count())
            .Select(g => Row(g.Key, g.Count().ToString(Inv), N(g.Sum(a => a.Liters ?? 0)))).ToList();

        return ("Suspected Leak Report",
            ["Continuous flow, after-hours flow and water-detected alerts that started in the period.",
             "Liters are the zone's recorded flow while the alert was open. " + CostEndpoints.EstimateNotice],
        [
            new("By zone", ["Zone", "Alerts", "Liters"], byZone),
            new("Alerts", ["Alert", "Type", "Zone", "Equipment", "Started", "Minutes", "Liters", "Est. cost (PHP)",
                "Occurrences", "Status", "Work order"], rows),
        ]);
    }

    // ------------------------------------------------------------------ TANK_LEVEL
    private async Task<(string, List<string>, List<ReportTable>)> TanksAsync(Ctx c, CancellationToken ct)
    {
        var daily = await db.QueryAsync("""
            SELECT e.name, (r.device_ts AT TIME ZONE @tz)::date AS d,
                   ROUND(MIN(r.value), 1), ROUND(AVG(r.value), 1), ROUND(MAX(r.value), 1), ROUND(MIN(r.volume_liters), 1)
            FROM sensor_readings r
            JOIN sensor_channels c ON c.id = r.channel_id AND c.type = 'TANK_LEVEL'
            JOIN equipment e ON e.id = r.equipment_id
            WHERE e.facility_id = @facility AND r.device_ts >= @start AND r.device_ts < @end
            GROUP BY e.name, d
            ORDER BY d, e.name
            """, r => Row(D(r.GetFieldValue<DateOnly>(1)), r.GetString(0), N(r.GetDecimal(2)), N(r.GetDecimal(3)),
                N(r.GetDecimal(4)), r.Nullable<decimal>(5) is { } v ? N(v) : ""), ct,
            ("tz", c.Facility.TimeZone), ("facility", c.Facility.Id), ("start", c.Start), ("end", c.End));

        var alerts = await AlertsAsync(c, [AlertType.LowTank, AlertType.CriticalTank], ct);
        return ("Tank Level Report", ["Daily tank level from the ultrasonic sensors (raw readings are kept 90 days)."],
        [
            new("Daily level", ["Date", "Tank", "Min %", "Avg %", "Max %", "Min volume (L)"], daily),
            new("Low and critical tank alerts", ["Alert", "Type", "Tank", "Started", "Status"],
                alerts.Select(a => Row(a.AlertNo, Label(a.Type), a.Equipment ?? "", Time(a.StartedAt, c.Tz), Label(a.Status))).ToList()),
        ]);
    }

    // ------------------------------------------------------------------ SENSOR_ACCURACY
    private async Task<(string, List<string>, List<ReportTable>)> AccuracyAsync(Ctx c, CancellationToken ct)
    {
        var s = await settings.AllAsync(ct);
        var sensors = db.SensorChannels.Where(ch => ch.Device.FacilityId == c.Facility.Id);
        var tests = await db.AccuracyTests.AsNoTracking()
            .Where(t => sensors.Any(ch => ch.Id == t.ChannelId) && t.TestedAt >= c.Start && t.TestedAt < c.End)
            .OrderBy(t => t.TestedAt)
            .Select(t => new
            {
                t.TestedAt, Sensor = sensors.Where(ch => ch.Id == t.ChannelId).Select(ch => ch.Device.DeviceCode + "/" + ch.ChannelKey).First(),
                t.FlowCondition, t.ActualValue, t.SensorValue, t.Unit, t.ErrorAbs, t.ErrorPct, t.Result,
                Tester = t.Tester.FirstName + " " + t.Tester.LastName,
            }).ToListAsync(ct);
        var factors = await db.CalibrationFactors.AsNoTracking()
            .Where(f => sensors.Any(ch => ch.Id == f.ChannelId) && f.EffectiveFrom < c.End)
            .OrderBy(f => f.EffectiveFrom)
            .Select(f => new
            {
                Sensor = sensors.Where(ch => ch.Id == f.ChannelId).Select(ch => ch.Device.DeviceCode + "/" + ch.ChannelKey).First(),
                f.KFactor, f.EffectiveFrom, Trials = f.TrialIds.Length, f.Note,
                By = db.Users.Where(u => u.Id == f.AppliedBy).Select(u => u.FirstName + " " + u.LastName).FirstOrDefault(),
            }).ToListAsync(ct);

        return ("Sensor Accuracy Report",
            [$"Flow tests pass at |error| ≤ {N(SettingsService.Number(s, "accuracy_pass_pct", 5))}%; " +
             $"tank tests at |error| ≤ {N(SettingsService.Number(s, "tank_accuracy_pass_cm", 2))} cm.",
             $"{tests.Count(t => t.Result == TestResult.Pass)} of {tests.Count} tests passed."],
        [
            new("Accuracy tests", ["Tested", "Sensor", "Flow", "Actual", "Sensor reading", "Unit", "Error", "Error %",
                "Result", "Tester"],
                tests.Select(t => Row(Time(t.TestedAt, c.Tz), t.Sensor, t.FlowCondition is { } f ? Label(f) : "",
                    N(t.ActualValue), N(t.SensorValue), t.Unit, N(t.ErrorAbs), N(t.ErrorPct), Label(t.Result), t.Tester)).ToList()),
            new("K-factor history", ["Sensor", "K (pulses/L)", "Effective from", "Trials", "Applied by", "Note"],
                factors.Select(f => Row(f.Sensor, N(f.KFactor), Time(f.EffectiveFrom, c.Tz), f.Trials.ToString(Inv),
                    f.By ?? "System", f.Note ?? "")).ToList()),
        ]);
    }

    // ------------------------------------------------------------------ MAINTENANCE
    private async Task<(string, List<string>, List<ReportTable>)> MaintenanceAsync(Ctx c, CancellationToken ct)
    {
        var orders = await db.WorkOrders.AsNoTracking()
            .Where(w => w.FacilityId == c.Facility.Id && w.CreatedAt >= c.Start && w.CreatedAt < c.End)
            .OrderBy(w => w.CreatedAt)
            .Select(w => new
            {
                w.WoNo, w.Title, w.Type, w.Priority, w.Status, Zone = w.Zone!.Name, Equipment = w.Equipment!.Name,
                Tech = w.AssignedToUser == null ? null : w.AssignedToUser.FirstName + " " + w.AssignedToUser.LastName,
                w.CreatedAt, w.ClosedAt,
                Finding = db.WorkOrderUpdates.Where(u => u.WorkOrderId == w.Id).OrderByDescending(u => u.CreatedAt)
                    .Select(u => u.Finding).FirstOrDefault(),
            }).ToListAsync(ct);

        var counts = string.Join(", ", orders.GroupBy(o => o.Status).OrderBy(g => g.Key)
            .Select(g => $"{g.Count()} {Label(g.Key).ToLowerInvariant()}"));
        return ("Maintenance Report",
            [$"{orders.Count} work orders created in the period{(orders.Count == 0 ? "." : $": {counts}.")}"],
        [
            new("Work orders", ["Work order", "Title", "Type", "Priority", "Status", "Zone", "Equipment", "Technician",
                "Created", "Closed", "Latest finding"],
                orders.Select(o => Row(o.WoNo, o.Title, Label(o.Type), Label(o.Priority), Label(o.Status), o.Zone ?? "",
                    o.Equipment ?? "", o.Tech ?? "", Time(o.CreatedAt, c.Tz), o.ClosedAt is { } x ? Time(x, c.Tz) : "",
                    o.Finding ?? "")).ToList()),
        ]);
    }

    // ------------------------------------------------------------------ shared
    private sealed record AlertRow(string AlertNo, AlertType Type, AlertStatus Status, string? Zone, string? Equipment,
        DateTimeOffset StartedAt, DateTimeOffset LastSeenAt, DateTimeOffset? ClosedAt, decimal? Liters,
        int OccurrenceCount, string? WoNo);

    private Task<List<AlertRow>> AlertsAsync(Ctx c, AlertType[] types, CancellationToken ct) =>
        db.Alerts.AsNoTracking()
            .Where(a => a.FacilityId == c.Facility.Id && types.Contains(a.Type) && a.StartedAt >= c.Start && a.StartedAt < c.End)
            .OrderBy(a => a.StartedAt)
            .Select(a => new AlertRow(a.AlertNo, a.Type, a.Status, a.Zone!.Name, a.Equipment!.Name, a.StartedAt,
                a.LastSeenAt, a.ClosedAt, a.LitersDuringAlert, a.OccurrenceCount,
                db.WorkOrders.Where(w => w.Id == a.WorkOrderId || w.AlertId == a.Id)
                    .OrderByDescending(w => w.CreatedAt).Select(w => w.WoNo).FirstOrDefault()))
            .ToListAsync(ct);

    private Task<List<Zone>> ZonesAsync(Ctx c, CancellationToken ct) =>
        db.Zones.AsNoTracking().Where(z => z.FacilityId == c.Facility.Id && z.DeletedAt == null)
            .OrderBy(z => z.Code).ToListAsync(ct);

    private static IEnumerable<DateOnly> Days(Ctx c) =>
        Enumerable.Range(0, c.To.DayNumber - c.From.DayNumber + 1).Select(c.From.AddDays);

    private static IReadOnlyList<string> Row(params string[] cells) => cells;

    private static string N(decimal v) => v.ToString("0.###", Inv);

    private static string Money(decimal? v) => v is { } m ? m.ToString("0.00", Inv) : "Rate not set";

    private static string D(DateOnly d) => d.ToString("yyyy-MM-dd", Inv);

    private static string Time(DateTimeOffset t, TimeZoneInfo tz) => LocalTime.Local(t, tz).ToString("yyyy-MM-dd HH:mm", Inv);

    // CONTINUOUS_FLOW → "Continuous flow"
    private static string Label<T>(T value) where T : struct, Enum
    {
        var s = PgLabel.Of(value).Replace('_', ' ').ToLowerInvariant();
        return char.ToUpperInvariant(s[0]) + s[1..];
    }
}
