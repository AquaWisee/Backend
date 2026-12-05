using System.Text.Json;
using Aquawise.Api.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Aquawise.Api.Data;

public class AquawiseDbContext(DbContextOptions<AquawiseDbContext> options, ICurrentUser currentUser)
    : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<UserFacility> UserFacilities => Set<UserFacility>();
    public DbSet<Facility> Facilities => Set<Facility>();
    public DbSet<Zone> Zones => Set<Zone>();
    public DbSet<Equipment> Equipment => Set<Equipment>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<SensorChannel> SensorChannels => Set<SensorChannel>();
    public DbSet<DeviceHeartbeat> DeviceHeartbeats => Set<DeviceHeartbeat>();
    public DbSet<SensorReading> SensorReadings => Set<SensorReading>();
    public DbSet<IngestRejection> IngestRejections => Set<IngestRejection>();
    public DbSet<CalibrationFactor> CalibrationFactors => Set<CalibrationFactor>();
    public DbSet<ConsumptionHourly> ConsumptionHourly => Set<ConsumptionHourly>();
    public DbSet<ConsumptionDaily> ConsumptionDaily => Set<ConsumptionDaily>();
    public DbSet<PumpRun> PumpRuns => Set<PumpRun>();
    public DbSet<RuleState> RuleStates => Set<RuleState>();
    public DbSet<MonitoringRule> MonitoringRules => Set<MonitoringRule>();
    public DbSet<WaterRate> WaterRates => Set<WaterRate>();
    public DbSet<Alert> Alerts => Set<Alert>();
    public DbSet<AuditLog> AuditLog => Set<AuditLog>();
    public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();

    /// <summary>Registers the PostgreSQL enum types with Npgsql (labels are UPPER_SNAKE).</summary>
    public static void ConfigureNpgsql(Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.NpgsqlDbContextOptionsBuilder o)
    {
        var t = UpperSnakeNameTranslator.Instance;
        o.MapEnum<UserRole>("user_role", nameTranslator: t);
        o.MapEnum<RecordStatus>("record_status", nameTranslator: t);
        o.MapEnum<EquipmentType>("equipment_type", nameTranslator: t);
        o.MapEnum<DeviceStatus>("device_status", nameTranslator: t);
        o.MapEnum<ChannelType>("channel_type", nameTranslator: t);
        o.MapEnum<ChannelHealth>("channel_health", nameTranslator: t);
        o.MapEnum<TankState>("tank_state", nameTranslator: t);
        o.MapEnum<PumpStatus>("pump_status", nameTranslator: t);
        o.MapEnum<AlertType>("alert_type", nameTranslator: t);
        o.MapEnum<AlertSeverity>("alert_severity", nameTranslator: t);
        o.MapEnum<AlertStatus>("alert_status", nameTranslator: t);
        o.MapEnum<RuleTarget>("rule_target", nameTranslator: t);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.Property(x => x.Email).HasColumnType("citext");
            e.HasMany(x => x.Facilities).WithOne().HasForeignKey(x => x.UserId);
            e.Ignore(x => x.FullName);
            e.Ignore(x => x.CanSignIn);
        });
        b.Entity<UserFacility>().HasKey(x => new { x.UserId, x.FacilityId });
        b.Entity<RefreshToken>(e =>
        {
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId);
            // Declared so EF inserts the new token before pointing the old one at it.
            e.HasOne<RefreshToken>().WithMany().HasForeignKey(x => x.ReplacedById);
        });

        // Foreign keys are declared even without navigation properties: EF Core orders
        // the INSERTs of one SaveChanges by them (e.g. a channel before its first K-factor row).
        b.Entity<UserFacility>().HasOne<Facility>().WithMany().HasForeignKey(x => x.FacilityId);
        b.Entity<Zone>().HasOne<Facility>().WithMany().HasForeignKey(x => x.FacilityId);
        b.Entity<Equipment>(e =>
        {
            e.HasOne<Facility>().WithMany().HasForeignKey(x => x.FacilityId);
            e.HasOne(x => x.Zone).WithMany().HasForeignKey(x => x.ZoneId);
        });
        b.Entity<Device>(e =>
        {
            e.HasOne<Facility>().WithMany().HasForeignKey(x => x.FacilityId);
            e.HasMany(x => x.Channels).WithOne(x => x.Device).HasForeignKey(x => x.DeviceId);
        });
        b.Entity<SensorChannel>(e =>
        {
            e.HasOne(x => x.Equipment).WithMany().HasForeignKey(x => x.EquipmentId);
            e.HasOne<Zone>().WithMany().HasForeignKey(x => x.ZoneId);
        });
        b.Entity<CalibrationFactor>().HasOne<SensorChannel>().WithMany().HasForeignKey(x => x.ChannelId);
        b.Entity<DeviceHeartbeat>().HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId);
        b.Entity<SensorReading>().HasOne<SensorChannel>().WithMany().HasForeignKey(x => x.ChannelId);

        b.Entity<AuditLog>(e =>
        {
            e.Property(x => x.Before).HasColumnType("jsonb");
            e.Property(x => x.After).HasColumnType("jsonb");
        });
        b.Entity<SystemSetting>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Value).HasColumnType("jsonb");
        });

        // Day 2–3: roll-ups, pump runs, rules engine, alerts
        b.Entity<ConsumptionHourly>(e =>
        {
            e.ToTable("consumption_hourly");
            e.HasKey(x => new { x.ZoneId, x.BucketStart });
        });
        b.Entity<ConsumptionDaily>(e =>
        {
            e.ToTable("consumption_daily");
            e.HasKey(x => new { x.ZoneId, x.BucketDate });
        });
        b.Entity<PumpRun>().HasOne<Equipment>().WithMany().HasForeignKey(x => x.EquipmentId);
        b.Entity<RuleState>(e =>
        {
            e.HasKey(x => new { x.TargetType, x.TargetId, x.Rule });
            e.Property(x => x.State).HasColumnType("jsonb");
        });
        b.Entity<MonitoringRule>(e =>
        {
            e.Property(x => x.Params).HasColumnType("jsonb");
            e.HasIndex(x => new { x.TargetType, x.TargetId, x.Rule }).IsUnique();
        });
        b.Entity<WaterRate>().HasOne<Facility>().WithMany().HasForeignKey(x => x.FacilityId);
        b.Entity<Alert>(e =>
        {
            e.Property(x => x.Details).HasColumnType("jsonb");
            e.Property(x => x.AlertNo).ValueGeneratedOnAdd();
            e.HasOne<Facility>().WithMany().HasForeignKey(x => x.FacilityId);
            e.HasOne(x => x.Zone).WithMany().HasForeignKey(x => x.ZoneId);
            e.HasOne(x => x.Equipment).WithMany().HasForeignKey(x => x.EquipmentId);
            e.HasOne(x => x.Device).WithMany().HasForeignKey(x => x.DeviceId);
            e.HasOne<SensorChannel>().WithMany().HasForeignKey(x => x.ChannelId);
            e.HasOne(x => x.AcknowledgedByUser).WithMany().HasForeignKey(x => x.AcknowledgedBy);
            e.HasOne(x => x.ClosedByUser).WithMany().HasForeignKey(x => x.ClosedBy);
        });

        // bigint GENERATED ALWAYS AS IDENTITY: never sent on insert
        b.Entity<SensorReading>().Property(x => x.Id).UseIdentityAlwaysColumn();
        b.Entity<DeviceHeartbeat>().Property(x => x.Id).UseIdentityAlwaysColumn();
        b.Entity<IngestRejection>().Property(x => x.Id).UseIdentityAlwaysColumn();
        b.Entity<AuditLog>().Property(x => x.Id).UseIdentityAlwaysColumn();
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in ChangeTracker.Entries<ITimestamped>())
        {
            if (entry.State == EntityState.Added)
            {
                entry.Entity.CreatedAt = now;
                entry.Entity.UpdatedAt = now;
            }
            else if (entry.State == EntityState.Modified)
            {
                entry.Entity.UpdatedAt = now;
            }
        }
        foreach (var entry in ChangeTracker.Entries<SystemSetting>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                entry.Entity.UpdatedAt = now;
                entry.Entity.UpdatedBy = currentUser.UserId;
            }
        }
        foreach (var entry in ChangeTracker.Entries<RefreshToken>().Where(e => e.State == EntityState.Added))
            entry.Entity.CreatedAt = now;
        foreach (var entry in ChangeTracker.Entries<CalibrationFactor>().Where(e => e.State == EntityState.Added))
            entry.Entity.CreatedAt = now;
        foreach (var entry in ChangeTracker.Entries<WaterRate>().Where(e => e.State == EntityState.Added))
            entry.Entity.CreatedAt = now;
        foreach (var entry in ChangeTracker.Entries<RuleState>()
                     .Where(e => e.State is EntityState.Added or EntityState.Modified))
            entry.Entity.UpdatedAt = now;

        AddAuditEntries(now);
        return await base.SaveChangesAsync(cancellationToken);
    }

    public override int SaveChanges() =>
        throw new NotSupportedException("Use SaveChangesAsync so audit entries are written.");

    // ------------------------------------------------------------------ audit
    // Columns whose values never go into audit_log. A change is recorded as "***".
    private static readonly HashSet<string> SecretProperties =
        [nameof(User.PasswordHash), nameof(Device.MqttPasswordHash)];

    // Columns that change on every login/heartbeat/reading; auditing them would flood the
    // log. Keyed by entity type: Device.Status (ONLINE/OFFLINE) is noise, User.Status
    // (deactivation) is exactly what the audit log is for.
    private static readonly HashSet<string> NoiseEverywhere =
        [nameof(ITimestamped.UpdatedAt), nameof(ITimestamped.CreatedAt)];

    private static readonly Dictionary<Type, HashSet<string>> NoiseByType = new()
    {
        [typeof(User)] = [nameof(User.LastLoginAt)],
        [typeof(Device)] =
        [
            nameof(Device.LastSeenAt), nameof(Device.LastHeartbeatAt), nameof(Device.Status),
            nameof(Device.Rssi), nameof(Device.IpAddress), nameof(Device.FirmwareVersion),
        ],
        [typeof(SensorChannel)] = [nameof(SensorChannel.LastReadingAt), nameof(SensorChannel.Health)],
    };

    private static bool IsNoise(Type type, string property) =>
        NoiseEverywhere.Contains(property) ||
        (NoiseByType.TryGetValue(type, out var set) && set.Contains(property));

    private void AddAuditEntries(DateTimeOffset now)
    {
        var entries = ChangeTracker.Entries<IAudited>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToList();

        foreach (var entry in entries)
        {
            var table = entry.Metadata.GetTableName() ?? entry.Metadata.ClrType.Name;
            var before = new Dictionary<string, object?>();
            var after = new Dictionary<string, object?>();
            var changed = false;

            foreach (var p in entry.Properties)
            {
                var name = p.Metadata.Name;
                if (IsNoise(entry.Metadata.ClrType, name)) continue;
                var secret = SecretProperties.Contains(name);
                var column = p.Metadata.GetColumnName();

                switch (entry.State)
                {
                    case EntityState.Added:
                        after[column] = secret ? Mask(p.CurrentValue) : p.CurrentValue;
                        changed = true;
                        break;
                    case EntityState.Deleted:
                        before[column] = secret ? Mask(p.OriginalValue) : p.OriginalValue;
                        changed = true;
                        break;
                    case EntityState.Modified when p.IsModified && !Equals(p.OriginalValue, p.CurrentValue):
                        before[column] = secret ? "***" : p.OriginalValue;
                        after[column] = secret ? "***" : p.CurrentValue;
                        changed = true;
                        break;
                }
            }
            if (!changed) continue;

            var action = entry.State switch
            {
                EntityState.Added => "CREATED",
                EntityState.Deleted => "DELETED",
                _ when IsSoftDelete(entry) => "DELETED",
                _ => "UPDATED",
            };

            AuditLog.Add(new AuditLog
            {
                ActorUserId = currentUser.UserId,
                Action = $"{table.ToUpperInvariant()}_{action}",
                EntityType = table,
                EntityId = KeyOf(entry),
                Before = before.Count > 0 ? JsonSerializer.Serialize(before, AuditJson) : null,
                After = after.Count > 0 ? JsonSerializer.Serialize(after, AuditJson) : null,
                IpAddress = currentUser.IpAddress,
                CreatedAt = now,
            });
        }
    }

    private static readonly JsonSerializerOptions AuditJson = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper) },
    };

    private static string? Mask(object? value) => value is null ? null : "***";

    private static bool IsSoftDelete(EntityEntry entry)
    {
        var deleted = entry.Properties.FirstOrDefault(p => p.Metadata.Name == "DeletedAt");
        return deleted is { IsModified: true, OriginalValue: null, CurrentValue: not null };
    }

    private static string? KeyOf(EntityEntry entry)
    {
        var key = entry.Metadata.FindPrimaryKey();
        if (key is null) return null;
        return string.Join(",", key.Properties.Select(p => entry.Property(p.Name).CurrentValue?.ToString()));
    }
}
