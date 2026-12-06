namespace Aquawise.Api.Data;

// EF Core entities for the tables used so far. Table and column names come from
// the snake_case naming convention (users.first_name <-> User.FirstName).
// The schema itself is owned by Data/Migrations/*.sql, not by EF Core: when a
// later sprint day needs another table (alerts, work_orders...), add its entity
// here; the table already exists.

/// <summary>Entity changes written to audit_log (NFR-12, FR-11.8).</summary>
public interface IAudited;

/// <summary>created_at / updated_at maintained by AquawiseDbContext.</summary>
public interface ITimestamped
{
    DateTimeOffset CreatedAt { get; set; }
    DateTimeOffset UpdatedAt { get; set; }
}

// ---------------------------------------------------------------- people
public class User : IAudited, ITimestamped
{
    public Guid Id { get; set; }
    public string? EmployeeNo { get; set; }
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string Email { get; set; } = "";
    public string? Phone { get; set; }
    public string PasswordHash { get; set; } = "";
    public UserRole Role { get; set; }
    public RecordStatus Status { get; set; } = RecordStatus.Active;
    public DateTimeOffset? LastLoginAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }

    public List<UserFacility> Facilities { get; set; } = [];

    public string FullName => $"{FirstName} {LastName}".Trim();
    public bool CanSignIn => Status == RecordStatus.Active && DeletedAt is null;
}

public class RefreshToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? ReplacedById { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public User User { get; set; } = null!;
}

public class UserFacility
{
    public Guid UserId { get; set; }
    public Guid FacilityId { get; set; }
}

// ---------------------------------------------------------------- places
public class Facility : IAudited, ITimestamped
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Type { get; set; }
    public string? Address { get; set; }
    public string TimeZone { get; set; } = "Asia/Manila";
    public RecordStatus Status { get; set; } = RecordStatus.Active;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public class Zone : IAudited, ITimestamped
{
    public Guid Id { get; set; }
    public Guid FacilityId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? LocationDescription { get; set; }
    public TimeOnly? QuietHoursStart { get; set; }
    public TimeOnly? QuietHoursEnd { get; set; }
    public decimal? DailyLimitLiters { get; set; }
    public RecordStatus Status { get; set; } = RecordStatus.Active;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

// ---------------------------------------------------------------- equipment and devices
[System.ComponentModel.DataAnnotations.Schema.Table("equipment")]
public class Equipment : IAudited, ITimestamped
{
    public Guid Id { get; set; }
    public Guid FacilityId { get; set; }
    public Guid? ZoneId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public EquipmentType Type { get; set; }
    public string? Brand { get; set; }
    public string? Model { get; set; }
    public string? SerialNo { get; set; }
    public string? LocationDescription { get; set; }
    public decimal? TankCapacityLiters { get; set; }
    public decimal? TankHeightCm { get; set; }
    public decimal? SensorOffsetCm { get; set; }
    public decimal? PumpRunningAmps { get; set; }
    public DateOnly? InstalledAt { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }

    public Zone? Zone { get; set; }
}

public class Device : IAudited, ITimestamped
{
    public Guid Id { get; set; }
    public Guid FacilityId { get; set; }
    public string DeviceCode { get; set; } = "";
    public string Name { get; set; } = "";
    public string? MqttPasswordHash { get; set; }
    public string? FirmwareVersion { get; set; }
    public string? IpAddress { get; set; }
    public short? Rssi { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    public DeviceStatus Status { get; set; } = DeviceStatus.Offline;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }

    public List<SensorChannel> Channels { get; set; } = [];
}

public class SensorChannel : IAudited, ITimestamped
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public string ChannelKey { get; set; } = "";
    public ChannelType Type { get; set; }
    public string? Model { get; set; }
    public Guid? ZoneId { get; set; }
    public Guid? EquipmentId { get; set; }
    public string? LocationDescription { get; set; }
    public decimal? ActiveKFactor { get; set; }
    public ChannelHealth Health { get; set; } = ChannelHealth.Stale;
    public DateTimeOffset? LastReadingAt { get; set; }
    public RecordStatus Status { get; set; } = RecordStatus.Active;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }

    public Device Device { get; set; } = null!;
    public Equipment? Equipment { get; set; }
}

public class DeviceHeartbeat
{
    public long Id { get; set; }
    public Guid DeviceId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public short? Rssi { get; set; }
    public int? UptimeS { get; set; }
    public int? FreeHeap { get; set; }
    public string? FirmwareVersion { get; set; }
    public string? IpAddress { get; set; }
}

// ---------------------------------------------------------------- readings
public class SensorReading
{
    public long Id { get; set; }
    public Guid ChannelId { get; set; }
    public Guid? ZoneId { get; set; }
    public Guid? EquipmentId { get; set; }
    public int Seq { get; set; }
    public DateTimeOffset DeviceTs { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public decimal RawValue { get; set; }
    public decimal Value { get; set; }
    public decimal? FlowLpm { get; set; }
    public decimal? VolumeLiters { get; set; }
    public decimal? KFactorUsed { get; set; }
}

public class IngestRejection
{
    public long Id { get; set; }
    public string? DeviceCode { get; set; }
    public string? ChannelKey { get; set; }
    public string? Topic { get; set; }
    public string? Payload { get; set; }
    public string Reason { get; set; } = "";
    public DateTimeOffset ReceivedAt { get; set; }
}

// ---------------------------------------------------------------- roll-ups (FR-1.11)
/// <summary>One UTC hour of a zone's flow. Written only by RollupWriter (upsert).</summary>
public class ConsumptionHourly
{
    public Guid ZoneId { get; set; }
    public DateTimeOffset BucketStart { get; set; }
    public decimal Liters { get; set; }
    public decimal MaxFlowLpm { get; set; }
    public int FlowSeconds { get; set; }
}

/// <summary>One facility-local day of a zone's flow (REVIEW R17).</summary>
public class ConsumptionDaily
{
    public Guid ZoneId { get; set; }
    public DateOnly BucketDate { get; set; }
    public decimal Liters { get; set; }
    public decimal MaxFlowLpm { get; set; }
    public int FlowSeconds { get; set; }
}

/// <summary>A pump start → stop (FR-4.7). StoppedAt null = running now.</summary>
public class PumpRun
{
    public Guid Id { get; set; }
    public Guid EquipmentId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? StoppedAt { get; set; }
    public int? DurationS { get; set; }
    public decimal? AvgAmps { get; set; }
}

// ---------------------------------------------------------------- monitoring (F3, FR-11.6)
/// <summary>Rules engine memory per target and rule (PRD §6.3), e.g. flow_started_at.</summary>
public class RuleState
{
    public RuleTarget TargetType { get; set; }
    public Guid TargetId { get; set; }
    public AlertType Rule { get; set; }
    public string State { get; set; } = "{}";   // jsonb
    public DateTimeOffset UpdatedAt { get; set; }
}

public class MonitoringRule : IAudited, ITimestamped
{
    public Guid Id { get; set; }
    public RuleTarget TargetType { get; set; }
    public Guid TargetId { get; set; }
    public AlertType Rule { get; set; }
    public bool Enabled { get; set; } = true;
    public string Params { get; set; } = "{}";  // jsonb, snake_case keys
    public AlertSeverity Severity { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class WaterRate : IAudited
{
    public Guid Id { get; set; }
    public Guid FacilityId { get; set; }
    public decimal RatePerM3 { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public string? Note { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

// ---------------------------------------------------------------- alerts (F5)
/// <summary>
/// Raised and refreshed by AlertService with raw SQL (one upsert on ux_alerts_one_open);
/// people change it through EF (acknowledge, dismiss, resolve), which the audit log records.
/// </summary>
public class Alert : IAudited, ITimestamped
{
    public Guid Id { get; set; }
    public string AlertNo { get; set; } = "";
    public Guid FacilityId { get; set; }
    public AlertType Type { get; set; }
    public AlertSeverity Severity { get; set; }
    public AlertStatus Status { get; set; } = AlertStatus.Open;
    public Guid? ZoneId { get; set; }
    public Guid? EquipmentId { get; set; }
    public Guid? DeviceId { get; set; }
    public Guid? ChannelId { get; set; }
    public string Title { get; set; } = "";
    public string Details { get; set; } = "{}";   // jsonb
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public int OccurrenceCount { get; set; } = 1;
    public decimal? LitersDuringAlert { get; set; }
    public Guid? AcknowledgedBy { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public Guid? ClosedBy { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? CloseReason { get; set; }
    public Guid? WorkOrderId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Zone? Zone { get; set; }
    public Equipment? Equipment { get; set; }
    public Device? Device { get; set; }
    public User? AcknowledgedByUser { get; set; }
    public User? ClosedByUser { get; set; }

    public static readonly AlertStatus[] OpenStatuses =
        [AlertStatus.Open, AlertStatus.Acknowledged, AlertStatus.InMaintenance];
}

// ---------------------------------------------------------------- calibration (F8)
public class CalibrationFactor
{
    public Guid Id { get; set; }
    public Guid ChannelId { get; set; }
    public decimal KFactor { get; set; }
    public Guid[] TrialIds { get; set; } = [];
    public DateTimeOffset EffectiveFrom { get; set; }
    public Guid? AppliedBy { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One calibration run (FR-8.1): pulses counted from the channel's readings between start and stop.</summary>
public class CalibrationTrial
{
    public Guid Id { get; set; }
    public Guid ChannelId { get; set; }
    public TrialStatus Status { get; set; } = TrialStatus.Running;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? StoppedAt { get; set; }
    public int? Pulses { get; set; }
    public decimal? ReferenceLiters { get; set; }
    public FlowCondition? FlowCondition { get; set; }
    public decimal? ComputedK { get; set; }
    public Guid TesterUserId { get; set; }
    public string? Notes { get; set; }

    public User Tester { get; set; } = null!;
}

/// <summary>FR-8.4–8.6. error_abs and error_pct are computed by the database.</summary>
public class AccuracyTest : ICreated
{
    public Guid Id { get; set; }
    public Guid ChannelId { get; set; }
    public decimal ActualValue { get; set; }
    public decimal SensorValue { get; set; }
    public string Unit { get; set; } = "L";
    public decimal ErrorAbs { get; set; }
    public decimal ErrorPct { get; set; }
    public FlowCondition? FlowCondition { get; set; }
    public TestResult Result { get; set; }
    public Guid TestedBy { get; set; }
    public DateTimeOffset TestedAt { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public User Tester { get; set; } = null!;
}

// ---------------------------------------------------------------- maintenance (F6, F7)
/// <summary>created_at set by AquawiseDbContext on insert.</summary>
public interface ICreated
{
    DateTimeOffset CreatedAt { get; set; }
}

/// <summary>History lives in work_order_events (append-only), so the work order itself is not audited twice.</summary>
public class WorkOrder : ITimestamped
{
    public Guid Id { get; set; }
    // null until saved: EF then leaves it out of the INSERT and the database numbers it (wo_no_seq).
    public string WoNo { get; set; } = null!;
    public Guid FacilityId { get; set; }
    public Guid? AlertId { get; set; }
    public WorkOrderType Type { get; set; }
    public string Title { get; set; } = "";
    public WorkOrderPriority Priority { get; set; } = WorkOrderPriority.Medium;
    public WorkOrderStatus Status { get; set; } = WorkOrderStatus.Reported;
    public Guid? ZoneId { get; set; }
    public Guid? EquipmentId { get; set; }
    public string? Instructions { get; set; }
    public DateOnly? TargetDate { get; set; }
    public Guid CreatedBy { get; set; }
    public Guid? AssignedTo { get; set; }
    public DateTimeOffset? AssignedAt { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public Guid? VerifiedBy { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? CancelReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Zone? Zone { get; set; }
    public Equipment? Equipment { get; set; }
    public Alert? Alert { get; set; }
    public User CreatedByUser { get; set; } = null!;
    public User? AssignedToUser { get; set; }
    public User? VerifiedByUser { get; set; }

    public static readonly WorkOrderStatus[] ClosedStatuses = [WorkOrderStatus.Completed, WorkOrderStatus.Cancelled];
}

public class WorkOrderEvent
{
    public long Id { get; set; }
    public Guid WorkOrderId { get; set; }
    public WorkOrderEventType Type { get; set; }
    public WorkOrderStatus? FromStatus { get; set; }
    public WorkOrderStatus? ToStatus { get; set; }
    public Guid ActorUserId { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset OccurredAt { get; set; }

    public User Actor { get; set; } = null!;
}

public class WorkOrderUpdate : ICreated
{
    public Guid Id { get; set; }
    public Guid WorkOrderId { get; set; }
    public Guid TechnicianId { get; set; }
    public bool ProblemFound { get; set; }
    public string Finding { get; set; } = "";
    public Guid? ConfirmedZoneId { get; set; }
    public Guid? ConfirmedEquipmentId { get; set; }
    public string? ConfirmedLocationText { get; set; }
    public string? ActionTaken { get; set; }
    public Guid? IdempotencyKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public User Technician { get; set; } = null!;
    public Zone? ConfirmedZone { get; set; }
    public Equipment? ConfirmedEquipment { get; set; }
    public List<MediaFile> Photos { get; set; } = [];
}

/// <summary>A file in object storage (Supabase private bucket, or local disk offline).</summary>
public class MediaFile : ICreated
{
    public Guid Id { get; set; }
    public MediaKind Kind { get; set; }
    public Guid? WorkOrderUpdateId { get; set; }
    public string StoragePath { get; set; } = "";
    public string MimeType { get; set; } = "";
    public int SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public Guid? UploadedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

// ---------------------------------------------------------------- reports, notifications (F9, push)
public class Report : ICreated
{
    public Guid Id { get; set; }
    public ReportType Type { get; set; }
    public ReportFormat Format { get; set; }
    public Guid FacilityId { get; set; }
    public DateOnly PeriodFrom { get; set; }
    public DateOnly PeriodTo { get; set; }
    public Guid? FileId { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public MediaFile? File { get; set; }
    public User RequestedByUser { get; set; } = null!;
}

/// <summary>F10 AI-assisted summary: the digest it was written from is kept with it (FR-10.3).</summary>
public class AiSummary : ICreated
{
    public Guid Id { get; set; }
    public Guid FacilityId { get; set; }
    public DateOnly PeriodFrom { get; set; }
    public DateOnly PeriodTo { get; set; }
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string Digest { get; set; } = "{}";    // jsonb
    public string Summary { get; set; } = "{}";   // jsonb
    public Guid RequestedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public int? TokensUsed { get; set; }

    public User RequestedByUser { get; set; } = null!;
}

public class Notification : ICreated
{
    public Guid Id { get; set; }
    public Guid RecipientUserId { get; set; }
    public string Type { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Body { get; set; }
    public string Payload { get; set; } = "{}";   // jsonb
    public Guid? WorkOrderId { get; set; }
    public Guid? AlertId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}

/// <summary>An FCM registration token of a signed-in phone or browser.</summary>
public class DeviceToken : ICreated
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public DevicePlatform Platform { get; set; }
    public string Token { get; set; } = "";
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

// ---------------------------------------------------------------- system
public class AuditLog
{
    public long Id { get; set; }
    public Guid? ActorUserId { get; set; }
    public string Action { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string? EntityId { get; set; }
    public string? Before { get; set; }   // jsonb
    public string? After { get; set; }    // jsonb
    public string? IpAddress { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class SystemSetting : IAudited
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";   // jsonb
    public string? Description { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
