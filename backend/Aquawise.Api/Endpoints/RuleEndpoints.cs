using System.Globalization;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Monitoring;
using Aquawise.Api.Monitoring.Rules;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

/// <summary>One rule of a target. A rule never saved shows enabled=false with the default params.</summary>
public sealed record RuleDto(AlertType Rule, bool Enabled, AlertSeverity Severity, RuleParams Params,
    bool Saved, DateTimeOffset? UpdatedAt, UserRef? UpdatedBy);

public sealed record ZoneRulesDto(Guid ZoneId, string? QuietHoursStart, string? QuietHoursEnd,
    decimal? DailyLimitLiters, IReadOnlyList<RuleDto> Rules);

public sealed record EquipmentRulesDto(Guid EquipmentId, EquipmentType EquipmentType, IReadOnlyList<RuleDto> Rules);

public sealed record RuleInput(AlertType Rule, bool Enabled, AlertSeverity Severity, RuleParams? Params);

/// <summary>PUT replaces quiet hours and the daily limit (null clears them); rules not listed stay as they are.</summary>
public sealed record ZoneRulesRequest(string? QuietHoursStart, string? QuietHoursEnd, decimal? DailyLimitLiters,
    IReadOnlyList<RuleInput>? Rules);

public sealed record EquipmentRulesRequest(IReadOnlyList<RuleInput>? Rules);

/// <summary>
/// FR-11.6 / US-05 thresholds: the Facility Manager sets durations, levels and severities
/// per zone and equipment. Quiet hours and the daily limit are written to zones, their single
/// source of truth (REVIEW R19). Saving clears the engine's cache, so the next reading is
/// judged with the new values; every change lands in audit_log (MonitoringRule is IAudited).
/// </summary>
public static class RuleEndpoints
{
    private static readonly AlertType[] ZoneRules =
        [AlertType.ContinuousFlow, AlertType.AfterHoursFlow, AlertType.HighConsumption, AlertType.WaterDetected];

    private static readonly AlertType[] EquipmentRules =
        [AlertType.LowTank, AlertType.CriticalTank, AlertType.PumpLongRun, AlertType.PumpShortCycling, AlertType.WaterDetected];

    public static void MapRuleEndpoints(this RouteGroupBuilder api)
    {
        var zones = api.MapGroup("/zones").WithTags("Thresholds");
        var equipment = api.MapGroup("/equipment").WithTags("Thresholds");

        zones.MapGet("/{id:guid}/rules", async (Guid id, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            var zone = await VisibleZoneAsync(db, cu, id, tracked: false, ct);
            return zone is null ? ApiError.NotFound("Zone").ToResult() : Results.Ok(await ZoneDtoAsync(db, zone, ct));
        }).RequireAuthorization(Policies.WebStaff).WithSummary("Monitoring rules, quiet hours and daily limit of a zone");

        zones.MapPut("/{id:guid}/rules", async (Guid id, ZoneRulesRequest req, AquawiseDbContext db, ICurrentUser cu,
            MonitoringConfigCache cache, CancellationToken ct) =>
        {
            var zone = await VisibleZoneAsync(db, cu, id, tracked: true, ct);
            if (zone is null) return ApiError.NotFound("Zone").ToResult();

            var v = new Validator();
            var start = Facilities.ParseTime(v, "quietHoursStart", req.QuietHoursStart);
            var end = Facilities.ParseTime(v, "quietHoursEnd", req.QuietHoursEnd);
            v.Check(start.HasValue == end.HasValue, "quietHoursEnd", "Set both quiet-hours times or neither.");
            v.Check(start is null || start != end, "quietHoursEnd", "Quiet hours cannot start and end at the same time.");
            v.Check(req.DailyLimitLiters is null or > 0, "dailyLimitLiters", "Must be greater than 0.");

            var inputs = req.Rules ?? [];
            ValidateInputs(v, inputs, RuleTarget.Zone, null);
            if (inputs.Any(r => r.Rule == AlertType.HighConsumption && r.Enabled) && req.DailyLimitLiters is null)
                v.Add("dailyLimitLiters", "Set a daily limit to turn on the high-consumption alert.");
            if (inputs.Any(r => r.Rule == AlertType.AfterHoursFlow && r.Enabled) && start is null)
                v.Add("quietHoursStart", "Set quiet hours to turn on the after-hours flow alert.");
            if (!v.IsValid) return v.ToError().ToResult();

            zone.QuietHoursStart = start;
            zone.QuietHoursEnd = end;
            zone.DailyLimitLiters = req.DailyLimitLiters;
            await UpsertAsync(db, cu, RuleTarget.Zone, zone.Id, inputs, ct);
            await db.SaveChangesAsync(ct);
            cache.Invalidate();
            return Results.Ok(await ZoneDtoAsync(db, zone, ct));
        }).RequireAuthorization(Policies.FacilityManager).WithSummary("Set a zone's rules, quiet hours and daily limit");

        equipment.MapGet("/{id:guid}/rules", async (Guid id, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            var eq = await VisibleEquipmentAsync(db, cu, id, ct);
            return eq is null ? ApiError.NotFound("Equipment").ToResult() : Results.Ok(await EquipmentDtoAsync(db, eq, ct));
        }).RequireAuthorization(Policies.WebStaff).WithSummary("Monitoring rules of a tank, pump or pipe section");

        equipment.MapPut("/{id:guid}/rules", async (Guid id, EquipmentRulesRequest req, AquawiseDbContext db,
            ICurrentUser cu, MonitoringConfigCache cache, CancellationToken ct) =>
        {
            var eq = await VisibleEquipmentAsync(db, cu, id, ct);
            if (eq is null) return ApiError.NotFound("Equipment").ToResult();

            var v = new Validator();
            var inputs = req.Rules ?? [];
            ValidateInputs(v, inputs, RuleTarget.Equipment, eq.Type);
            if (eq.Type == EquipmentType.Tank && v.IsValid)
            {
                // CRITICAL must be below LOW, comparing the values that will be saved.
                var saved = await SavedAsync(db, RuleTarget.Equipment, eq.Id, ct);
                decimal Level(AlertType t, decimal fallback) =>
                    inputs.FirstOrDefault(r => r.Rule == t)?.Params?.LevelPct
                    ?? (saved.TryGetValue(t, out var r) ? RuleParams.FromDb(r.Params).LevelPct : null)
                    ?? fallback;
                if (Level(AlertType.CriticalTank, RuleDefaults.CriticalTankPct) >= Level(AlertType.LowTank, RuleDefaults.LowTankPct))
                    v.Add("rules", "The critical tank level must be below the low tank level.");
            }
            if (!v.IsValid) return v.ToError().ToResult();

            await UpsertAsync(db, cu, RuleTarget.Equipment, eq.Id, inputs, ct);
            await db.SaveChangesAsync(ct);
            cache.Invalidate();
            return Results.Ok(await EquipmentDtoAsync(db, eq, ct));
        }).RequireAuthorization(Policies.FacilityManager).WithSummary("Set a tank's or pump's rules");
    }

    // ------------------------------------------------------------------ helpers
    private static Task<Zone?> VisibleZoneAsync(AquawiseDbContext db, ICurrentUser cu, Guid id, bool tracked,
        CancellationToken ct)
    {
        var visible = db.VisibleFacilityIds(cu);
        var q = tracked ? db.Zones : db.Zones.AsNoTracking();
        return q.SingleOrDefaultAsync(z => z.Id == id && z.DeletedAt == null && visible.Contains(z.FacilityId), ct);
    }

    private static Task<Equipment?> VisibleEquipmentAsync(AquawiseDbContext db, ICurrentUser cu, Guid id,
        CancellationToken ct)
    {
        var visible = db.VisibleFacilityIds(cu);
        return db.Equipment.AsNoTracking()
            .SingleOrDefaultAsync(e => e.Id == id && e.DeletedAt == null && visible.Contains(e.FacilityId), ct);
    }

    private static void ValidateInputs(Validator v, IReadOnlyList<RuleInput> inputs, RuleTarget target,
        EquipmentType? equipmentType)
    {
        for (var i = 0; i < inputs.Count; i++)
        {
            var r = inputs[i];
            if (!RuleDefaults.AppliesTo(r.Rule, target, equipmentType))
            {
                v.Add($"rules[{i}].rule", $"{Label(r.Rule)} does not apply here.");
                continue;
            }
            if (inputs.Take(i).Any(x => x.Rule == r.Rule))
                v.Add($"rules[{i}].rule", $"{Label(r.Rule)} is listed twice.");
            foreach (var (field, message) in RuleDefaults.Validate(r.Rule, r.Params ?? new RuleParams()))
                v.Add($"rules[{i}].params.{field}", message);
        }
    }

    private static async Task UpsertAsync(AquawiseDbContext db, ICurrentUser cu, RuleTarget target, Guid targetId,
        IReadOnlyList<RuleInput> inputs, CancellationToken ct)
    {
        if (inputs.Count == 0) return;
        var rows = await db.MonitoringRules.Where(r => r.TargetType == target && r.TargetId == targetId)
            .ToDictionaryAsync(r => r.Rule, ct);
        foreach (var input in inputs)
        {
            var json = RuleDefaults.Normalize(input.Rule, input.Params ?? new RuleParams()).ToDb();
            if (!rows.TryGetValue(input.Rule, out var row))
            {
                db.MonitoringRules.Add(new MonitoringRule
                {
                    Id = Guid.NewGuid(), TargetType = target, TargetId = targetId, Rule = input.Rule,
                    Enabled = input.Enabled, Severity = input.Severity, Params = json, UpdatedBy = cu.UserId,
                });
                continue;
            }
            // jsonb comes back re-formatted: compare parsed values so an unchanged rule writes no audit entry.
            var changed = row.Enabled != input.Enabled || row.Severity != input.Severity
                          || RuleParams.FromDb(row.Params) != RuleParams.FromDb(json);
            if (!changed) continue;
            row.Enabled = input.Enabled;
            row.Severity = input.Severity;
            row.Params = json;
            row.UpdatedBy = cu.UserId;
        }
    }

    private static Task<Dictionary<AlertType, MonitoringRule>> SavedAsync(AquawiseDbContext db, RuleTarget target,
        Guid id, CancellationToken ct) =>
        db.MonitoringRules.AsNoTracking().Where(r => r.TargetType == target && r.TargetId == id)
            .ToDictionaryAsync(r => r.Rule, ct);

    private static async Task<List<RuleDto>> RulesAsync(AquawiseDbContext db, RuleTarget target, Guid id,
        IEnumerable<AlertType> applicable, CancellationToken ct)
    {
        var saved = await SavedAsync(db, target, id, ct);
        var userIds = saved.Values.Where(r => r.UpdatedBy != null).Select(r => r.UpdatedBy!.Value).Distinct().ToList();
        var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => new UserRef(u.Id, u.FullName), ct);

        return applicable.Select(rule => saved.TryGetValue(rule, out var r)
                ? new RuleDto(rule, r.Enabled, r.Severity, RuleParams.FromDb(r.Params), true, r.UpdatedAt,
                    r.UpdatedBy is { } u && users.TryGetValue(u, out var who) ? who : null)
                : new RuleDto(rule, false, DefaultSeverity(rule), DefaultParams(rule), false, null, null))
            .ToList();
    }

    private static async Task<ZoneRulesDto> ZoneDtoAsync(AquawiseDbContext db, Zone z, CancellationToken ct) =>
        new(z.Id, z.QuietHoursStart?.ToString("HH:mm", CultureInfo.InvariantCulture),
            z.QuietHoursEnd?.ToString("HH:mm", CultureInfo.InvariantCulture), z.DailyLimitLiters,
            await RulesAsync(db, RuleTarget.Zone, z.Id, ZoneRules, ct));

    private static async Task<EquipmentRulesDto> EquipmentDtoAsync(AquawiseDbContext db, Equipment e,
        CancellationToken ct) =>
        new(e.Id, e.Type, await RulesAsync(db, RuleTarget.Equipment, e.Id,
            EquipmentRules.Where(r => RuleDefaults.AppliesTo(r, RuleTarget.Equipment, e.Type)), ct));

    private static AlertSeverity DefaultSeverity(AlertType rule) => rule switch
    {
        AlertType.AfterHoursFlow or AlertType.WaterDetected or AlertType.CriticalTank => AlertSeverity.High,
        AlertType.HighConsumption => AlertSeverity.Low,
        _ => AlertSeverity.Medium,
    };

    private static RuleParams DefaultParams(AlertType rule) => rule switch
    {
        AlertType.ContinuousFlow => new() { Minutes = RuleDefaults.ContinuousMinutes, BreakMinutes = RuleDefaults.BreakMinutes, MinFlowLpm = RuleDefaults.MinFlowLpm },
        AlertType.AfterHoursFlow => new() { Minutes = RuleDefaults.AfterHoursMinutes, MinFlowLpm = RuleDefaults.MinFlowLpm },
        AlertType.WaterDetected => new() { ConsecutiveWet = RuleDefaults.ConsecutiveWet },
        AlertType.LowTank => new() { LevelPct = RuleDefaults.LowTankPct },
        AlertType.CriticalTank => new() { LevelPct = RuleDefaults.CriticalTankPct },
        AlertType.PumpLongRun => new() { Minutes = RuleDefaults.PumpLongRunMinutes },
        AlertType.PumpShortCycling => new() { MaxStarts = RuleDefaults.ShortCycleMaxStarts, WindowMinutes = RuleDefaults.ShortCycleWindowMinutes },
        _ => new(),
    };

    private static string Label(AlertType t) => UpperSnakeNameTranslator.Instance.TranslateMemberName(t.ToString());
}
