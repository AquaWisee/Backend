using System.Linq.Expressions;
using System.Text.Json;
using Aquawise.Api.Data;
using Aquawise.Api.Endpoints;
using Aquawise.Api.Readings;

namespace Aquawise.Api.Alerts;

public sealed record AlertRef(Guid Id, string AlertNo, AlertType Type, AlertSeverity Severity, AlertStatus Status);

public sealed record DeviceRef(Guid Id, string DeviceCode, string Name);

/// <summary>Alert lists, dashboard and the alert.raised / alert.updated / alert.closed events.</summary>
public sealed record AlertSummary(Guid Id, string AlertNo, Guid FacilityId, AlertType Type, AlertSeverity Severity,
    AlertStatus Status, string Title, ZoneRef? Zone, EquipmentRef? Equipment, DeviceRef? Device,
    DateTimeOffset StartedAt, DateTimeOffset LastSeenAt, int OccurrenceCount, decimal? LitersDuringAlert,
    Guid? WorkOrderId, DateTimeOffset? AcknowledgedAt, DateTimeOffset? ClosedAt);

public sealed record AlertRuleView(bool Enabled, AlertSeverity Severity, Monitoring.Rules.RuleParams Params);

/// <summary>FR-3.5 suspected-leak detail.</summary>
public sealed record AlertDetail(AlertSummary Alert, JsonElement Details, AlertRuleView? Rule,
    int DurationSeconds, decimal? EstimatedCostPhp, UserRef? AcknowledgedBy, UserRef? ClosedBy, string? CloseReason,
    IReadOnlyList<ReadingDto> LatestReadings, DateTimeOffset ChartFrom, DateTimeOffset ChartTo);

public sealed record DismissAlertRequest(string? Reason);

public sealed record ResolveAlertRequest(string? Note);

public sealed record SuspectedLeakZone(ZoneRef Zone, AlertSeverity HighestSeverity, DateTimeOffset Since,
    IReadOnlyList<AlertSummary> Alerts);

public static class AlertProjections
{
    public static readonly Expression<Func<Alert, AlertSummary>> ToSummary = a => new AlertSummary(
        a.Id, a.AlertNo, a.FacilityId, a.Type, a.Severity, a.Status, a.Title,
        a.Zone == null ? null : new ZoneRef(a.Zone.Id, a.Zone.Code, a.Zone.Name, a.Zone.LocationDescription),
        a.Equipment == null ? null : new EquipmentRef(a.Equipment.Id, a.Equipment.Code, a.Equipment.Name, a.Equipment.Type),
        a.Device == null ? null : new DeviceRef(a.Device.Id, a.Device.DeviceCode, a.Device.Name),
        a.StartedAt, a.LastSeenAt, a.OccurrenceCount, a.LitersDuringAlert, a.WorkOrderId,
        a.AcknowledgedAt, a.ClosedAt);

    /// <summary>Leak-type alerts shown on the dashboard's "suspected leak" list (FR-2.6, FR-3.5).</summary>
    public static readonly AlertType[] LeakTypes =
        [AlertType.ContinuousFlow, AlertType.AfterHoursFlow, AlertType.WaterDetected];

    /// <summary>Flow alerts whose liters_during_alert is the zone's flow since started_at (FR-3.6).</summary>
    public static bool TracksLiters(AlertType t) => t is AlertType.ContinuousFlow or AlertType.AfterHoursFlow;
}
