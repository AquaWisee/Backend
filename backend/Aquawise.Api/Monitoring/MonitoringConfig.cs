using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Monitoring.Rules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Aquawise.Api.Monitoring;

public sealed record RuleConfig(Guid Id, RuleTarget TargetType, Guid TargetId, AlertType Rule, bool Enabled,
    AlertSeverity Severity, RuleParams Params);

public sealed record ZoneConfig(Guid Id, Guid FacilityId, string Code, string Name, TimeOnly? QuietHoursStart,
    TimeOnly? QuietHoursEnd, decimal? DailyLimitLiters);

public sealed record EquipmentConfig(Guid Id, Guid FacilityId, Guid? ZoneId, string Code, string Name,
    EquipmentType Type, decimal? PumpRunningAmps);

/// <summary>
/// Everything the rules engine looks up per reading: rules, zones (quiet hours, daily
/// limit), equipment and facility time zones. The tables are tiny, so the whole set is
/// cached and reloaded after <see cref="MonitoringConfigCache.Ttl"/> or when the
/// threshold API saves (FR-11.6: "the next evaluation uses the new value").
/// </summary>
public sealed class MonitoringConfig(
    IReadOnlyDictionary<(RuleTarget, Guid, AlertType), RuleConfig> rules,
    IReadOnlyDictionary<Guid, ZoneConfig> zones,
    IReadOnlyDictionary<Guid, EquipmentConfig> equipment,
    IReadOnlyDictionary<Guid, TimeZoneInfo> facilityZones)
{
    public IReadOnlyDictionary<Guid, ZoneConfig> Zones => zones;
    public IReadOnlyDictionary<Guid, EquipmentConfig> Equipment => equipment;

    /// <summary>The rule if it exists and is enabled.</summary>
    public RuleConfig? Rule(RuleTarget target, Guid id, AlertType rule) =>
        rules.TryGetValue((target, id, rule), out var r) && r.Enabled ? r : null;

    public TimeZoneInfo TimeZone(Guid facilityId) =>
        facilityZones.TryGetValue(facilityId, out var tz) ? tz : LocalTime.Zone(null);

    public ZoneConfig? Zone(Guid? id) => id is { } z && zones.TryGetValue(z, out var c) ? c : null;

    public EquipmentConfig? EquipmentById(Guid? id) => id is { } e && equipment.TryGetValue(e, out var c) ? c : null;

    /// <summary>LOW / CRITICAL thresholds for a tank, from its rules or the defaults.</summary>
    public (decimal Low, decimal Critical) TankThresholds(Guid equipmentId) =>
        (rules.TryGetValue((RuleTarget.Equipment, equipmentId, AlertType.LowTank), out var low)
             ? low.Params.LevelPct ?? RuleDefaults.LowTankPct : RuleDefaults.LowTankPct,
         rules.TryGetValue((RuleTarget.Equipment, equipmentId, AlertType.CriticalTank), out var crit)
             ? crit.Params.LevelPct ?? RuleDefaults.CriticalTankPct : RuleDefaults.CriticalTankPct);
}

public sealed class MonitoringConfigCache(IServiceScopeFactory scopes, IMemoryCache cache)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private const string CacheKey = "monitoring_config";

    public async Task<MonitoringConfig> GetAsync(CancellationToken ct = default)
    {
        if (cache.TryGetValue(CacheKey, out MonitoringConfig? hit) && hit is not null) return hit;

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AquawiseDbContext>();
        var rules = await db.MonitoringRules.AsNoTracking().ToListAsync(ct);
        var zones = await db.Zones.AsNoTracking().Where(z => z.DeletedAt == null).ToListAsync(ct);
        var equipment = await db.Equipment.AsNoTracking().Where(e => e.DeletedAt == null).ToListAsync(ct);
        var facilities = await db.Facilities.AsNoTracking().Select(f => new { f.Id, f.TimeZone }).ToListAsync(ct);

        var config = new MonitoringConfig(
            rules.ToDictionary(r => (r.TargetType, r.TargetId, r.Rule),
                r => new RuleConfig(r.Id, r.TargetType, r.TargetId, r.Rule, r.Enabled, r.Severity,
                    RuleParams.FromDb(r.Params))),
            zones.ToDictionary(z => z.Id, z => new ZoneConfig(z.Id, z.FacilityId, z.Code, z.Name,
                z.QuietHoursStart, z.QuietHoursEnd, z.DailyLimitLiters)),
            equipment.ToDictionary(e => e.Id, e => new EquipmentConfig(e.Id, e.FacilityId, e.ZoneId, e.Code, e.Name,
                e.Type, e.PumpRunningAmps)),
            facilities.ToDictionary(f => f.Id, f => LocalTime.Zone(f.TimeZone)));
        cache.Set(CacheKey, config, Ttl);
        return config;
    }

    public void Invalidate() => cache.Remove(CacheKey);
}

/// <summary>
/// Serialises ingestion and the sweep: both read and write rule_states, pump_runs and
/// device status, and the API runs as a single instance (PRD §6.1).
/// </summary>
public sealed class MonitoringLock
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        return new Releaser(_gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release();
        }
    }
}
