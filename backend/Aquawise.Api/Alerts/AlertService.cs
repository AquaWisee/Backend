using System.Text.Json;
using Aquawise.Api.Data;
using Aquawise.Api.Notifications;
using Aquawise.Api.Realtime;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Alerts;

/// <summary>What a rule hands to <see cref="AlertService"/>. Exactly one target set is used for de-duplication.</summary>
public sealed record AlertSignal(Guid FacilityId, AlertType Type, AlertSeverity Severity, Guid? ZoneId,
    Guid? EquipmentId, Guid? DeviceId, Guid? ChannelId, string Title, DateTimeOffset StartedAt, DateTimeOffset SeenAt,
    IReadOnlyDictionary<string, object?> Details);

/// <summary>
/// Raises and refreshes alerts with FR-5.8 de-duplication: one open alert per type and
/// target. The guarantee is the partial unique index ux_alerts_one_open; the upsert names
/// it as the conflict target, so ingestion and the sweep can never open two.
/// Runs inside the caller's transaction; events go out through <see cref="LiveEvents"/>
/// after the caller commits.
/// </summary>
public sealed class AlertService(AquawiseDbContext db, LiveEvents live, NotificationService notifications,
    ILogger<AlertService> logger)
{
    private const string OpenTarget = """
        (type, COALESCE(zone_id,      '00000000-0000-0000-0000-000000000000'::uuid),
               COALESCE(equipment_id, '00000000-0000-0000-0000-000000000000'::uuid),
               COALESCE(device_id,    '00000000-0000-0000-0000-000000000000'::uuid))
        WHERE status IN ('OPEN','ACKNOWLEDGED','IN_MAINTENANCE')
        """;

    private const string SameOpenAlert = """
        type = @type::alert_type
        AND zone_id IS NOT DISTINCT FROM @zone::uuid
        AND equipment_id IS NOT DISTINCT FROM @equipment::uuid
        AND device_id IS NOT DISTINCT FROM @device::uuid
        AND status IN ('OPEN','ACKNOWLEDGED','IN_MAINTENANCE')
        """;

    /// <summary>
    /// A new episode crossed the threshold (<see cref="Monitoring.Rules.RuleOutcome.Fire"/>).
    /// An open alert from an earlier episode: count one more occurrence instead of opening a
    /// second (FR-5.8). No open alert: insert one.
    /// </summary>
    public async Task RaiseAsync(AlertSignal s, CancellationToken ct)
    {
        var details = new Dictionary<string, object?>(s.Details) { ["cleared_at"] = null };

        // Repeat episode of an open alert: count it. Tried first because an INSERT that ends in
        // ON CONFLICT still takes a number from alert_no_seq, which would leave gaps in AL-YYYY-nnnnnn.
        var repeated = await db.QuerySingleAsync($"""
            UPDATE alerts SET occurrence_count = occurrence_count + 1,
                              last_seen_at     = GREATEST(last_seen_at, @seen),
                              severity         = GREATEST(severity, @severity::alert_severity),
                              details          = details || @details::jsonb,
                              updated_at       = now()
            WHERE {SameOpenAlert}
            RETURNING id
            """, r => (Guid?)r.GetGuid(0), ct,
            ("type", PgLabel.Of(s.Type)), ("zone", s.ZoneId), ("equipment", s.EquipmentId), ("device", s.DeviceId),
            ("seen", s.SeenAt), ("severity", PgLabel.Of(s.Severity)),
            ("details", JsonSerializer.Serialize(details, Monitoring.Rules.RuleParams.DbJson)));
        if (repeated is { } existing)
        {
            await UpdateLitersAsync(existing, s.Type, ct);
            logger.LogInformation("{Type} alert repeated ({Title})", s.Type, s.Title);
            await PublishAsync(existing, LiveEventNames.AlertUpdated, ct);
            return;
        }

        // No open alert. The conflict target is ux_alerts_one_open itself, so even a concurrent
        // raise for the same target can only end up counting on the one open alert.
        var row = await db.QuerySingleAsync($"""
            INSERT INTO alerts AS a (facility_id, type, severity, zone_id, equipment_id, device_id, channel_id,
                                     title, details, started_at, last_seen_at)
            VALUES (@facility, @type::alert_type, @severity::alert_severity, @zone::uuid, @equipment::uuid,
                    @device::uuid, @channel::uuid, @title, @details::jsonb, @started, @seen)
            ON CONFLICT {OpenTarget}
            DO UPDATE SET occurrence_count = a.occurrence_count + 1,
                          last_seen_at     = GREATEST(a.last_seen_at, EXCLUDED.last_seen_at),
                          severity         = GREATEST(a.severity, EXCLUDED.severity),
                          details          = a.details || EXCLUDED.details,
                          updated_at       = now()
            RETURNING id, (xmax = 0) AS inserted
            """,
            r => (Id: r.GetGuid(0), Inserted: r.GetBoolean(1)), ct,
            Args(s, details));

        await UpdateLitersAsync(row.Id, s.Type, ct);
        logger.LogInformation("{Type} alert {Action} ({Title})", s.Type, row.Inserted ? "raised" : "repeated", s.Title);
        await PublishAsync(row.Id, row.Inserted ? LiveEventNames.AlertRaised : LiveEventNames.AlertUpdated, ct);

        // Contract §6: a new HIGH alert reaches managers and supervisors even when the dashboard is closed.
        if (row.Inserted && s.Severity == AlertSeverity.High)
        {
            var staff = await notifications.StaffAsync(s.FacilityId, [UserRole.FacilityManager, UserRole.Supervisor], ct);
            notifications.Notify(staff, NotificationTypes.AlertRaised, s.Title,
                "Severity HIGH. Open the alert to acknowledge it or create a work order.", alertId: row.Id);
        }
    }

    /// <summary>The episode that fired is still going: refresh last_seen_at (and liters). Never opens an alert.</summary>
    public async Task TouchAsync(AlertSignal s, CancellationToken ct)
    {
        var ids = await db.QueryAsync($"""
            UPDATE alerts SET last_seen_at = GREATEST(last_seen_at, @seen),
                              details      = details || @details::jsonb,
                              updated_at   = now()
            WHERE {SameOpenAlert}
            RETURNING id
            """, r => r.GetGuid(0), ct,
            ("type", PgLabel.Of(s.Type)), ("zone", s.ZoneId), ("equipment", s.EquipmentId), ("device", s.DeviceId),
            ("seen", s.SeenAt), ("details", JsonSerializer.Serialize(s.Details, Monitoring.Rules.RuleParams.DbJson)));
        foreach (var id in ids) await UpdateLitersAsync(id, s.Type, ct);
    }

    /// <summary>The condition ended. The alert stays open for a person to close; the UI shows "condition cleared".</summary>
    public async Task MarkClearedAsync(AlertType type, Guid? zoneId, Guid? equipmentId, Guid? deviceId,
        DateTimeOffset at, CancellationToken ct)
    {
        var details = JsonSerializer.Serialize(new Dictionary<string, object?> { ["cleared_at"] = at });
        var ids = await db.QueryAsync($"""
            UPDATE alerts SET details = details || @details::jsonb, updated_at = now()
            WHERE {SameOpenAlert}
            RETURNING id
            """, r => r.GetGuid(0), ct,
            ("type", PgLabel.Of(type)), ("zone", zoneId), ("equipment", equipmentId), ("device", deviceId),
            ("details", details));
        foreach (var id in ids) await PublishAsync(id, LiveEventNames.AlertUpdated, ct);
    }

    /// <summary>Sends the alert's summary to its facility (after commit).</summary>
    public async Task PublishAsync(Guid alertId, string eventName, CancellationToken ct)
    {
        var summary = await db.Alerts.AsNoTracking().Where(a => a.Id == alertId)
            .Select(AlertProjections.ToSummary).SingleOrDefaultAsync(ct);
        if (summary is not null) live.ToFacility(summary.FacilityId, eventName, summary);
    }

    // FR-3.6: water that flowed in the zone since the alert started.
    private Task UpdateLitersAsync(Guid alertId, AlertType type, CancellationToken ct) =>
        !AlertProjections.TracksLiters(type)
            ? Task.CompletedTask
            : db.ExecuteAsync("""
                UPDATE alerts a SET liters_during_alert = (
                    SELECT ROUND(COALESCE(SUM(r.value), 0), 2)
                    FROM sensor_readings r
                    JOIN sensor_channels c ON c.id = r.channel_id AND c.type = 'FLOW'
                    WHERE r.zone_id = a.zone_id AND r.device_ts >= a.started_at)
                WHERE a.id = @id AND a.zone_id IS NOT NULL
                """, ct, ("id", alertId));

    private static (string, object?)[] Args(AlertSignal s, IReadOnlyDictionary<string, object?> details) =>
    [
        ("facility", s.FacilityId), ("type", PgLabel.Of(s.Type)), ("severity", PgLabel.Of(s.Severity)),
        ("zone", s.ZoneId), ("equipment", s.EquipmentId), ("device", s.DeviceId), ("channel", s.ChannelId),
        ("title", s.Title.Length > 150 ? s.Title[..150] : s.Title),
        ("details", JsonSerializer.Serialize(details, Monitoring.Rules.RuleParams.DbJson)),
        ("started", s.StartedAt), ("seen", s.SeenAt),
    ];
}
