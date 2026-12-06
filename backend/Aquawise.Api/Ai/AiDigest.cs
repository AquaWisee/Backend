using System.Text.Json;
using Aquawise.Api.Alerts;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Readings;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Ai;

/// <summary>
/// FR-10.3: the only figures the AI may use. Aggregates for one facility and period, with
/// zones and equipment as "Name (CODE)". No user names, emails or photos (NFR-11).
/// Stored with the summary so every figure can be checked.
/// </summary>
public sealed record AiDigest(string Facility, DateOnly From, DateOnly To, DateOnly PreviousFrom, DateOnly PreviousTo,
    DigestConsumption Consumption, DigestAlerts Alerts, DigestWorkOrders WorkOrders);

public sealed record DigestConsumption(decimal Liters, decimal PreviousLiters, decimal? ChangePct,
    decimal? EstimatedCostPhp, decimal? PreviousCostPhp, IReadOnlyList<DigestZone> Zones);

public sealed record DigestZone(string Zone, decimal Liters, decimal PreviousLiters, decimal? ChangePct,
    decimal? EstimatedCostPhp, decimal PeakFlowLpm);

/// <summary>occurrences: an open alert counts each repeat of its condition (FR-5.8).</summary>
public sealed record DigestAlerts(int Alerts, int Occurrences, int HighSeverity, int StillOpen,
    IReadOnlyList<DigestCount> ByType, IReadOnlyList<DigestZoneAlerts> ByZone, IReadOnlyList<string> RepeatedLeakZones);

public sealed record DigestZoneAlerts(string Zone, int Alerts, int LeakOccurrences, IReadOnlyList<string> Types);

public sealed record DigestWorkOrders(int Created, int Completed, int Cancelled, int Open, int Returned,
    IReadOnlyList<DigestCount> OpenByPriority, IReadOnlyList<DigestCount> RepeatedEquipment);

public sealed record DigestCount(string Name, int Count);

// Facts loaded from the database, shaped by AiDigest.Build (pure, unit-tested).
public sealed record AlertFact(AlertType Type, AlertSeverity Severity, Guid? ZoneId, Guid? EquipmentId,
    int Occurrences, AlertStatus Status);

public sealed record WorkOrderFact(WorkOrderPriority Priority, WorkOrderStatus Status, Guid? EquipmentId,
    bool CreatedInPeriod, bool CompletedInPeriod, bool CancelledInPeriod);

public static class AiJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}

public static class AiDigestShape
{
    public static AiDigest Build(string facility, DateOnly from, DateOnly to,
        IReadOnlyDictionary<Guid, string> zones, IReadOnlyDictionary<Guid, string> equipment,
        IReadOnlyList<ZoneDay> current, IReadOnlyList<ZoneDay> previous,
        IReadOnlyList<AlertFact> alerts, IReadOnlyList<WorkOrderFact> workOrders, int returned)
    {
        var days = to.DayNumber - from.DayNumber + 1;
        string Zone(Guid id) => zones.TryGetValue(id, out var z) ? z : "Unknown zone";

        var zoneRows = zones.Keys
            .Select(id =>
            {
                var cur = current.Where(d => d.ZoneId == id).ToList();
                var prev = previous.Where(d => d.ZoneId == id).Sum(d => d.Liters);
                var liters = cur.Sum(d => d.Liters);
                return new DigestZone(Zone(id), Round(liters), Round(prev), Change(liters, prev),
                    ConsumptionQueries.SumCost(cur), cur.Count == 0 ? 0 : cur.Max(d => d.MaxFlowLpm));
            })
            .OrderByDescending(z => z.Liters).ToList();
        var total = current.Sum(d => d.Liters);
        var prevTotal = previous.Sum(d => d.Liters);

        var byZone = alerts.Where(a => a.ZoneId is not null).GroupBy(a => a.ZoneId!.Value)
            .Select(g => new DigestZoneAlerts(Zone(g.Key), g.Count(),
                g.Where(a => AlertProjections.LeakTypes.Contains(a.Type)).Sum(a => a.Occurrences),
                g.Select(a => PgLabel.Of(a.Type)).Distinct().Order().ToList()))
            .OrderByDescending(z => z.LeakOccurrences).ThenByDescending(z => z.Alerts).ToList();

        // Equipment with more than one issue: work orders plus alert occurrences on it.
        var issues = workOrders.Where(w => w.EquipmentId is not null).Select(w => (Id: w.EquipmentId!.Value, N: 1))
            .Concat(alerts.Where(a => a.EquipmentId is not null).Select(a => (Id: a.EquipmentId!.Value, N: a.Occurrences)))
            .GroupBy(x => x.Id)
            .Select(g => new DigestCount(equipment.TryGetValue(g.Key, out var e) ? e : "Unknown equipment", g.Sum(x => x.N)))
            .Where(c => c.Count >= 2).OrderByDescending(c => c.Count).ToList();

        var open = workOrders.Where(w => !WorkOrder.ClosedStatuses.Contains(w.Status)).ToList();

        return new AiDigest(facility, from, to, from.AddDays(-days), from.AddDays(-1),
            new DigestConsumption(Round(total), Round(prevTotal), Change(total, prevTotal),
                ConsumptionQueries.SumCost(current), ConsumptionQueries.SumCost(previous), zoneRows),
            new DigestAlerts(alerts.Count, alerts.Sum(a => a.Occurrences),
                alerts.Count(a => a.Severity == AlertSeverity.High),
                alerts.Count(a => Alert.OpenStatuses.Contains(a.Status)),
                alerts.GroupBy(a => PgLabel.Of(a.Type)).Select(g => new DigestCount(g.Key, g.Count()))
                    .OrderByDescending(c => c.Count).ToList(),
                byZone,
                byZone.Where(z => z.LeakOccurrences >= 2).Select(z => z.Zone).ToList()),
            new DigestWorkOrders(workOrders.Count(w => w.CreatedInPeriod), workOrders.Count(w => w.CompletedInPeriod),
                workOrders.Count(w => w.CancelledInPeriod), open.Count, returned,
                open.GroupBy(w => PgLabel.Of(w.Priority)).Select(g => new DigestCount(g.Key, g.Count()))
                    .OrderBy(c => c.Name).ToList(),
                issues));
    }

    /// <summary>% change from the previous period; null when the previous period had no use.</summary>
    public static decimal? Change(decimal current, decimal previous) =>
        previous == 0 ? null : Math.Round((current - previous) / previous * 100m, 1, MidpointRounding.AwayFromZero);

    private static decimal Round(decimal liters) => Math.Round(liters, 1, MidpointRounding.AwayFromZero);
}

/// <summary>Loads the facts for AiDigestShape.Build.</summary>
public sealed class AiDigestBuilder(AquawiseDbContext db)
{
    public async Task<AiDigest> BuildAsync(Facility facility, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var tz = LocalTime.Zone(facility.TimeZone);
        var days = to.DayNumber - from.DayNumber + 1;
        var start = LocalTime.StartOfDay(from, tz);
        var end = LocalTime.StartOfDay(to.AddDays(1), tz);

        var zones = await db.Zones.AsNoTracking().Where(z => z.FacilityId == facility.Id && z.DeletedAt == null)
            .ToDictionaryAsync(z => z.Id, z => $"{z.Name} ({z.Code})", ct);
        var equipment = await db.Equipment.AsNoTracking().Where(e => e.FacilityId == facility.Id)
            .ToDictionaryAsync(e => e.Id, e => $"{e.Name} ({e.Code})", ct);

        var current = await ConsumptionQueries.DailyAsync(db, facility.Id, from, to, ct);
        var previous = await ConsumptionQueries.DailyAsync(db, facility.Id, from.AddDays(-days), from.AddDays(-1), ct);

        // Alerts active at any time in the period.
        var alerts = await db.Alerts.AsNoTracking()
            .Where(a => a.FacilityId == facility.Id && a.StartedAt < end && a.LastSeenAt >= start)
            .Select(a => new AlertFact(a.Type, a.Severity, a.ZoneId, a.EquipmentId, a.OccurrenceCount, a.Status))
            .ToListAsync(ct);

        // Work orders that existed in the period and were not closed before it.
        var workOrders = await db.WorkOrders.AsNoTracking()
            .Where(w => w.FacilityId == facility.Id && w.CreatedAt < end && (w.ClosedAt == null || w.ClosedAt >= start))
            .Select(w => new WorkOrderFact(w.Priority, w.Status, w.EquipmentId, w.CreatedAt >= start,
                w.Status == WorkOrderStatus.Completed && w.ClosedAt < end,
                w.Status == WorkOrderStatus.Cancelled && w.ClosedAt < end))
            .ToListAsync(ct);

        var returned = await db.WorkOrderEvents.CountAsync(e => e.Type == WorkOrderEventType.Returned
            && e.OccurredAt >= start && e.OccurredAt < end
            && db.WorkOrders.Any(w => w.Id == e.WorkOrderId && w.FacilityId == facility.Id), ct);

        return AiDigestShape.Build($"{facility.Name} ({facility.Code})", from, to, zones, equipment,
            current, previous, alerts, workOrders, returned);
    }
}
