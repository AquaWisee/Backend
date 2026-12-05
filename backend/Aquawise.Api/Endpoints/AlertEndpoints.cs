using System.Linq.Expressions;
using System.Text.Json;
using Aquawise.Api.Alerts;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Monitoring.Rules;
using Aquawise.Api.Readings;
using Aquawise.Api.Realtime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

/// <summary>F5 alerts: list, suspected-leak detail (FR-3.5), acknowledge, dismiss with reason (US-04), resolve.</summary>
public static class AlertEndpoints
{
    private static readonly Func<Alert, AlertSummary> ToSummaryFn = AlertProjections.ToSummary.Compile();

    private static readonly Dictionary<string, Expression<Func<Alert, object?>>> SortKeys = new()
    {
        ["startedAt"] = a => a.StartedAt,
        ["lastSeenAt"] = a => a.LastSeenAt,
        ["severity"] = a => a.Severity,
        ["alertNo"] = a => a.AlertNo,
        ["status"] = a => a.Status,
    };

    public static void MapAlertEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/alerts").WithTags("Alerts").RequireAuthorization(Policies.WebStaff);

        g.MapGet("/", async ([AsParameters] ListQuery q, Guid? facilityId, [FromQuery] string[]? status,
            string? severity, string? type, Guid? zoneId, Guid? equipmentId, DateTimeOffset? from, DateTimeOffset? to,
            AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            var statuses = new List<AlertStatus>();
            foreach (var s in status ?? [])
            {
                if (!ApiEnum.TryParse<AlertStatus>(s, out var st))
                    return ApiError.Validation("status", ApiEnum.Allowed<AlertStatus>()).ToResult();
                if (st is { } v) statuses.Add(v);
            }
            if (!ApiEnum.TryParse<AlertSeverity>(severity, out var sev))
                return ApiError.Validation("severity", ApiEnum.Allowed<AlertSeverity>()).ToResult();
            if (!ApiEnum.TryParse<AlertType>(type, out var typ))
                return ApiError.Validation("type", ApiEnum.Allowed<AlertType>()).ToResult();

            var query = Visible(db, cu);
            if (facilityId is not null) query = query.Where(a => a.FacilityId == facilityId);
            if (statuses.Count > 0) query = query.Where(a => statuses.Contains(a.Status));
            if (sev is not null) query = query.Where(a => a.Severity == sev);
            if (typ is not null) query = query.Where(a => a.Type == typ);
            if (zoneId is not null) query = query.Where(a => a.ZoneId == zoneId);
            if (equipmentId is not null) query = query.Where(a => a.EquipmentId == equipmentId);
            if (from is { } f) query = query.Where(a => a.StartedAt >= f.ToUniversalTime());
            if (to is { } t) query = query.Where(a => a.StartedAt < t.ToUniversalTime());
            if (q.Search is { } search)
                query = query.Where(a => EF.Functions.ILike(a.Title, $"%{search}%") || EF.Functions.ILike(a.AlertNo, $"%{search}%"));

            return Results.Ok(await q.ApplySort(query, SortKeys, "-startedAt")
                .ToPagedAsync(q, AlertProjections.ToSummary, ct));
        }).WithSummary("List alerts (repeat status for several: ?status=OPEN&status=ACKNOWLEDGED)");

        g.MapGet("/{id:guid}", async (Guid id, AquawiseDbContext db, ICurrentUser cu, SettingsService settings,
            CancellationToken ct) =>
        {
            var detail = await DetailAsync(db, cu, settings, id, ct);
            return detail is null ? ApiError.NotFound("Alert").ToResult() : Results.Ok(detail);
        }).WithSummary("Alert detail: suspected-leak card with readings, rule, liters and estimated cost");

        g.MapPost("/{id:guid}/acknowledge", (Guid id, AquawiseDbContext db, ICurrentUser cu, AlertService alerts,
                LiveEvents live, SettingsService settings, CancellationToken ct) =>
            ChangeAsync(db, cu, alerts, live, settings, id, ct, a =>
            {
                if (a.Status == AlertStatus.Acknowledged) return null;   // already done: idempotent
                if (a.Status != AlertStatus.Open) return Transition(a);
                a.Status = AlertStatus.Acknowledged;
                a.AcknowledgedBy = cu.UserId;
                a.AcknowledgedAt = DateTimeOffset.UtcNow;
                return null;
            })).WithSummary("Acknowledge an open alert");

        g.MapPost("/{id:guid}/dismiss", (Guid id, DismissAlertRequest req, AquawiseDbContext db, ICurrentUser cu,
                AlertService alerts, LiveEvents live, SettingsService settings, CancellationToken ct) =>
        {
            var v = new Validator().Require("reason", req.Reason, 1000);
            if (!v.IsValid) return Task.FromResult(v.ToError().ToResult());
            return ChangeAsync(db, cu, alerts, live, settings, id, ct, a =>
            {
                if (a.Status is not (AlertStatus.Open or AlertStatus.Acknowledged)) return Transition(a);
                Close(a, cu, AlertStatus.Dismissed, req.Reason!.Trim());
                return null;
            });
        }).WithSummary("Dismiss an alert as a false alarm (reason required)");

        g.MapPost("/{id:guid}/resolve", (Guid id, ResolveAlertRequest req, AquawiseDbContext db, ICurrentUser cu,
                AlertService alerts, LiveEvents live, SettingsService settings, CancellationToken ct) =>
        {
            var v = new Validator().MaxLength("note", req.Note, 1000);
            if (!v.IsValid) return Task.FromResult(v.ToError().ToResult());
            return ChangeAsync(db, cu, alerts, live, settings, id, ct, a =>
            {
                if (a.Status == AlertStatus.InMaintenance)
                    return ApiError.Conflict("INVALID_STATUS_TRANSITION",
                        "This alert has a work order; it is resolved when the work order is verified.");
                if (a.Status is not (AlertStatus.Open or AlertStatus.Acknowledged)) return Transition(a);
                Close(a, cu, AlertStatus.Resolved, string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim());
                return null;
            });
        }).WithSummary("Resolve an alert without a work order");

        api.MapGet("/facilities/{id:guid}/suspected-leaks", async (Guid id, AquawiseDbContext db, ICurrentUser cu,
            CancellationToken ct) =>
        {
            if (!await db.CanSeeFacilityAsync(cu, id, ct)) return ApiError.NotFound("Facility").ToResult();
            return Results.Ok(await SuspectedLeaksAsync(db, id, ct));
        }).WithTags("Alerts").RequireAuthorization(Policies.WebStaff)
          .WithSummary("Zones with an open leak-type alert (continuous flow, after-hours flow, water detected)");
    }

    // ------------------------------------------------------------------ queries
    private static IQueryable<Alert> Visible(AquawiseDbContext db, ICurrentUser cu)
    {
        var visible = db.VisibleFacilityIds(cu);
        return db.Alerts.AsNoTracking().Where(a => visible.Contains(a.FacilityId));
    }

    public static async Task<List<SuspectedLeakZone>> SuspectedLeaksAsync(AquawiseDbContext db, Guid facilityId,
        CancellationToken ct)
    {
        var alerts = await db.Alerts.AsNoTracking()
            .Where(a => a.FacilityId == facilityId && a.ZoneId != null
                        && Alert.OpenStatuses.Contains(a.Status) && AlertProjections.LeakTypes.Contains(a.Type))
            .OrderByDescending(a => a.Severity).ThenBy(a => a.StartedAt)
            .Select(AlertProjections.ToSummary)
            .ToListAsync(ct);
        return alerts.GroupBy(a => a.Zone!.Id)
            .Select(z => new SuspectedLeakZone(z.First().Zone!, z.Max(a => a.Severity), z.Min(a => a.StartedAt), z.ToList()))
            .OrderByDescending(z => z.HighestSeverity).ThenBy(z => z.Since)
            .ToList();
    }

    private static async Task<AlertDetail?> DetailAsync(AquawiseDbContext db, ICurrentUser cu, SettingsService settings,
        Guid id, CancellationToken ct)
    {
        var a = await Visible(db, cu)
            .Include(x => x.Zone).Include(x => x.Equipment).Include(x => x.Device)
            .Include(x => x.AcknowledgedByUser).Include(x => x.ClosedByUser)
            .SingleOrDefaultAsync(x => x.Id == id, ct);
        if (a is null) return null;

        var (targetType, targetId) = a.DeviceId is { } d ? (RuleTarget.Device, d)
            : a.EquipmentId is { } e ? (RuleTarget.Equipment, e)
            : (RuleTarget.Zone, a.ZoneId!.Value);
        var rule = await db.MonitoringRules.AsNoTracking()
            .Where(r => r.TargetType == targetType && r.TargetId == targetId && r.Rule == a.Type)
            .Select(r => new { r.Enabled, r.Severity, r.Params })
            .SingleOrDefaultAsync(ct);

        var now = DateTimeOffset.UtcNow;
        var tz = LocalTime.Zone(await ReadingEndpoints.FacilityZoneAsync(db, a.FacilityId, ct));
        var rate = await ConsumptionQueries.RateOnAsync(db, a.FacilityId, LocalTime.Date(now, tz), ct);

        var channels = a.EquipmentId is { } eq ? db.SensorChannels.Where(c => c.EquipmentId == eq)
            : a.ZoneId is { } z ? db.SensorChannels.Where(c => c.ZoneId == z)
            : db.SensorChannels.Where(c => c.DeviceId == a.DeviceId);
        var readings = await ReadingMapping.LatestAsync(db, channels,
            await ReadingEndpoints.StaleBeforeAsync(settings, now, ct), ct);

        var end = a.ClosedAt ?? a.LastSeenAt;
        // FR-3.5 2-hour chart around the leak: ends a little after the last sign of it, never in the future.
        var lastActivity = a.LastSeenAt > end ? a.LastSeenAt : end;
        var chartTo = lastActivity.AddMinutes(10) < now ? lastActivity.AddMinutes(10) : now;
        return new AlertDetail(
            ToSummaryFn(a),
            JsonDocument.Parse(a.Details).RootElement.Clone(),
            rule is null ? null : new AlertRuleView(rule.Enabled, rule.Severity, RuleParams.FromDb(rule.Params)),
            (int)Math.Max(0, (end - a.StartedAt).TotalSeconds),
            a.LitersDuringAlert is { } liters ? ConsumptionQueries.Cost(liters, rate) : null,
            a.AcknowledgedByUser is { } ack ? new UserRef(ack.Id, ack.FullName) : null,
            a.ClosedByUser is { } closer ? new UserRef(closer.Id, closer.FullName) : null,
            a.CloseReason,
            readings,
            chartTo.AddHours(-2), chartTo);
    }

    // ------------------------------------------------------------------ status changes
    private static async Task<IResult> ChangeAsync(AquawiseDbContext db, ICurrentUser cu, AlertService alerts,
        LiveEvents live, SettingsService settings, Guid id, CancellationToken ct, Func<Alert, ApiError?> change)
    {
        var visible = db.VisibleFacilityIds(cu);
        var alert = await db.Alerts.SingleOrDefaultAsync(a => a.Id == id && visible.Contains(a.FacilityId), ct);
        if (alert is null) return ApiError.NotFound("Alert").ToResult();

        if (change(alert) is { } error) return error.ToResult();
        await db.SaveChangesAsync(ct);

        await alerts.PublishAsync(id, alert.Status is AlertStatus.Resolved or AlertStatus.Dismissed
            ? LiveEventNames.AlertClosed : LiveEventNames.AlertUpdated, ct);
        await live.FlushAsync();
        return Results.Ok(await DetailAsync(db, cu, settings, id, ct));
    }

    private static void Close(Alert a, ICurrentUser cu, AlertStatus status, string? reason)
    {
        a.Status = status;
        a.ClosedBy = cu.UserId;
        a.ClosedAt = DateTimeOffset.UtcNow;
        a.CloseReason = reason;
    }

    private static ApiError Transition(Alert a) =>
        ApiError.Conflict("INVALID_STATUS_TRANSITION",
            $"The alert is {UpperSnakeNameTranslator.Instance.TranslateMemberName(a.Status.ToString())}; reload it.");
}
