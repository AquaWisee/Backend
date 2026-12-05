using System.Text.Json;
using System.Text.Json.Serialization;
using Aquawise.Api.Data;

namespace Aquawise.Api.Monitoring.Rules;

/// <summary>
/// monitoring_rules.params. Stored with snake_case keys ({"minutes": 2, "break_minutes": 2});
/// the API sends the same fields in camelCase. Each rule uses only some of them; quiet
/// hours and the daily limit live on zones, not here (REVIEW R19).
/// </summary>
public sealed record RuleParams
{
    public int? Minutes { get; init; }
    public int? BreakMinutes { get; init; }
    public decimal? MinFlowLpm { get; init; }
    public int? ConsecutiveWet { get; init; }
    public decimal? LevelPct { get; init; }
    public int? MaxStarts { get; init; }
    public int? WindowMinutes { get; init; }
    public int? MissedHeartbeats { get; init; }

    public static readonly JsonSerializerOptions DbJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper) },
    };

    public static RuleParams FromDb(string json)
    {
        try { return JsonSerializer.Deserialize<RuleParams>(json, DbJson) ?? new RuleParams(); }
        catch (JsonException) { return new RuleParams(); }
    }

    public string ToDb() => JsonSerializer.Serialize(this, DbJson);
}

/// <summary>
/// The defaults the engine falls back to when a param is missing (PRD §4.1, demo values
/// from 0002_seed_rig.sql), and the params validator used by the threshold API.
/// </summary>
public static class RuleDefaults
{
    public const int ContinuousMinutes = 30;
    public const int BreakMinutes = 2;
    public const decimal MinFlowLpm = 1.0m;
    public const int AfterHoursMinutes = 5;
    public const int ConsecutiveWet = 2;
    public const decimal LowTankPct = 30m;
    public const decimal CriticalTankPct = 15m;
    public const decimal TankHysteresisPct = 2m;
    public const int PumpLongRunMinutes = 45;
    public const int ShortCycleMaxStarts = 6;
    public const int ShortCycleWindowMinutes = 60;

    /// <summary>Which rules apply to which target (the threshold API refuses the rest).</summary>
    public static bool AppliesTo(AlertType rule, RuleTarget target, EquipmentType? equipmentType) => (rule, target) switch
    {
        (AlertType.ContinuousFlow or AlertType.AfterHoursFlow or AlertType.HighConsumption or AlertType.WaterDetected,
            RuleTarget.Zone) => true,
        (AlertType.WaterDetected, RuleTarget.Equipment) => true,
        (AlertType.LowTank or AlertType.CriticalTank, RuleTarget.Equipment) => equipmentType == EquipmentType.Tank,
        (AlertType.PumpLongRun or AlertType.PumpShortCycling, RuleTarget.Equipment) => equipmentType == EquipmentType.Pump,
        (AlertType.DeviceOffline, RuleTarget.Device) => true,
        _ => false,
    };

    /// <summary>Field errors for one rule's params, keyed by the camelCase API field name.</summary>
    public static IEnumerable<(string Field, string Message)> Validate(AlertType rule, RuleParams p)
    {
        switch (rule)
        {
            case AlertType.ContinuousFlow:
                if (Bad(p.Minutes, 1, 1440, required: true)) yield return ("minutes", "Required, 1 to 1440.");
                if (Bad(p.BreakMinutes, 1, 120)) yield return ("breakMinutes", "1 to 120.");
                if (Bad(p.MinFlowLpm, 0.1m, 35m)) yield return ("minFlowLpm", "0.1 to 35 L/min.");
                break;
            case AlertType.AfterHoursFlow:
                if (Bad(p.Minutes, 1, 1440, required: true)) yield return ("minutes", "Required, 1 to 1440.");
                if (Bad(p.BreakMinutes, 1, 120)) yield return ("breakMinutes", "1 to 120.");
                if (Bad(p.MinFlowLpm, 0.1m, 35m)) yield return ("minFlowLpm", "0.1 to 35 L/min.");
                break;
            case AlertType.WaterDetected:
                if (Bad(p.ConsecutiveWet, 1, 20)) yield return ("consecutiveWet", "1 to 20 readings.");
                break;
            case AlertType.LowTank:
            case AlertType.CriticalTank:
                if (Bad(p.LevelPct, 0m, 100m, required: true)) yield return ("levelPct", "Required, 0 to 100 %.");
                break;
            case AlertType.PumpLongRun:
                if (Bad(p.Minutes, 1, 1440, required: true)) yield return ("minutes", "Required, 1 to 1440.");
                break;
            case AlertType.PumpShortCycling:
                if (Bad(p.MaxStarts, 1, 100, required: true)) yield return ("maxStarts", "Required, 1 to 100.");
                if (Bad(p.WindowMinutes, 1, 1440, required: true)) yield return ("windowMinutes", "Required, 1 to 1440.");
                break;
            case AlertType.DeviceOffline:
                if (Bad(p.MissedHeartbeats, 1, 20)) yield return ("missedHeartbeats", "1 to 20.");
                break;
        }
    }

    /// <summary>Keeps only the params the rule uses, so stored JSON stays clean.</summary>
    public static RuleParams Normalize(AlertType rule, RuleParams p) => rule switch
    {
        AlertType.ContinuousFlow or AlertType.AfterHoursFlow =>
            new() { Minutes = p.Minutes, BreakMinutes = p.BreakMinutes, MinFlowLpm = p.MinFlowLpm },
        AlertType.WaterDetected => new() { ConsecutiveWet = p.ConsecutiveWet },
        AlertType.LowTank or AlertType.CriticalTank => new() { LevelPct = p.LevelPct },
        AlertType.PumpLongRun => new() { Minutes = p.Minutes },
        AlertType.PumpShortCycling => new() { MaxStarts = p.MaxStarts, WindowMinutes = p.WindowMinutes },
        AlertType.DeviceOffline => new() { MissedHeartbeats = p.MissedHeartbeats },
        _ => new(),
    };

    private static bool Bad(int? v, int min, int max, bool required = false) =>
        v is null ? required : v < min || v > max;

    private static bool Bad(decimal? v, decimal min, decimal max, bool required = false) =>
        v is null ? required : v < min || v > max;
}
