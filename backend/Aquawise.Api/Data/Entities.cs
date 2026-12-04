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

// ---------------------------------------------------------------- calibration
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
