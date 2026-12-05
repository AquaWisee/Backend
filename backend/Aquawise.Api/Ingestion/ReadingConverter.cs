using Aquawise.Api.Data;

namespace Aquawise.Api.Ingestion;

/// <summary>What ingestion needs to know about one registered channel.</summary>
public sealed record ChannelInfo(Guid Id, string Key, ChannelType Type, Guid? ZoneId, Guid? EquipmentId,
    decimal? KFactor, decimal? TankHeightCm, decimal? SensorOffsetCm, decimal? TankCapacityLiters,
    decimal? PumpRunningAmps = null);

/// <summary>§4.1 limits; loaded from system_settings.</summary>
public sealed record IngestLimits(
    decimal DefaultKFactor = 450m,
    decimal MinDetectableFlowLpm = 1.0m,
    decimal MaxFlowLpm = 35m,
    decimal MinDistanceCm = 20m,
    decimal MaxDistanceCm = 450m,
    decimal MinCurrentA = 0m,
    decimal MaxCurrentA = 5m,
    int MaxClockSkewS = 60,
    int MaxBacklogS = 86_400);

/// <summary>A row for sensor_readings. PumpRunning is not stored: it is derived for pump runs and events.</summary>
public sealed record ReadingRow(Guid ChannelId, Guid? ZoneId, Guid? EquipmentId, int Seq, DateTimeOffset DeviceTs,
    decimal RawValue, decimal Value, decimal? FlowLpm, decimal? VolumeLiters, decimal? KFactorUsed,
    bool? PumpRunning = null);

public sealed record ConversionResult(IReadOnlyList<ReadingRow> Readings,
    IReadOnlyList<(string? ChannelKey, string Reason)> Rejections, string? MessageRejection);

/// <summary>
/// Validates and converts raw node values (FR-1.8, FR-1.9, FR-4.1). Pure: no I/O,
/// so every rule here is unit-tested.
/// <list type="bullet">
/// <item>FLOW: liters = pulses / K; L/min = liters / interval_s × 60; below the minimum detectable flow both are 0</item>
/// <item>TANK_LEVEL: level % from tank height and sensor offset, clamped 0–100; volume = capacity × level</item>
/// <item>PUMP_CURRENT: amps as sent; running at or above the pump's running amps (default 0.30 A)</item>
/// <item>WATER_CONTACT: 1 wet, 0 dry</item>
/// </list>
/// </summary>
public static class ReadingConverter
{
    public static ConversionResult Convert(TelemetryMessage msg, IReadOnlyDictionary<string, ChannelInfo> channels,
        IngestLimits limits, DateTimeOffset receivedAt)
    {
        if (msg.DeviceTs > receivedAt.AddSeconds(limits.MaxClockSkewS))
            return Reject("CLOCK_AHEAD");
        if (msg.DeviceTs < receivedAt.AddSeconds(-limits.MaxBacklogS))
            return Reject("TOO_OLD");

        var readings = new List<ReadingRow>();
        var rejections = new List<(string?, string)>(msg.EntryErrors);
        // sensor_readings.seq is integer; the node's uint32 counter wraps after 680 years at 5 s.
        var seq = (int)(msg.Seq % int.MaxValue);

        foreach (var raw in msg.Values)
        {
            if (!channels.TryGetValue(raw.ChannelKey, out var ch))
            {
                rejections.Add((raw.ChannelKey, "UNKNOWN_CHANNEL"));
                continue;
            }
            if (ExpectedKind(ch.Type) != raw.Kind)
            {
                rejections.Add((raw.ChannelKey, "CHANNEL_TYPE_MISMATCH"));
                continue;
            }

            var (row, reason) = ch.Type switch
            {
                ChannelType.Flow => Flow(ch, raw.Value, msg.IntervalS, limits),
                ChannelType.TankLevel => Tank(ch, raw.Value, limits),
                ChannelType.PumpCurrent => Pump(ch, raw.Value, limits),
                ChannelType.WaterContact => (new Partial(raw.Value, raw.Value, null, null, null), null),
                _ => (null, "UNSUPPORTED_CHANNEL"),
            };

            if (reason is not null) { rejections.Add((raw.ChannelKey, reason)); continue; }
            readings.Add(new ReadingRow(ch.Id, ch.ZoneId, ch.EquipmentId, seq, msg.DeviceTs,
                row!.Raw, row.Value, row.FlowLpm, row.VolumeLiters, row.KFactor, row.PumpRunning));
        }

        return new ConversionResult(readings, rejections, null);

        ConversionResult Reject(string reason) => new([], [], reason);
    }

    private sealed record Partial(decimal Raw, decimal Value, decimal? FlowLpm, decimal? VolumeLiters, decimal? KFactor,
        bool? PumpRunning = null);

    /// <summary>PRD §4.1 / D2: the ACS712 reads about 0.30 A or more while the rig pump runs.</summary>
    public const decimal DefaultPumpRunningAmps = 0.30m;

    private static ValueKind ExpectedKind(ChannelType t) => t switch
    {
        ChannelType.Flow => ValueKind.Pulses,
        ChannelType.TankLevel => ValueKind.Centimeters,
        ChannelType.PumpCurrent => ValueKind.Amps,
        _ => ValueKind.Wet,
    };

    private static (Partial?, string?) Flow(ChannelInfo ch, decimal pulses, decimal intervalS, IngestLimits l)
    {
        var k = ch.KFactor is > 0 ? ch.KFactor.Value : l.DefaultKFactor;
        var liters = pulses / k;
        var lpm = liters / intervalS * 60m;
        if (lpm > l.MaxFlowLpm) return (null, "OUT_OF_RANGE");

        // §4.1: flow below the YF-S201's minimum detectable rate is recorded as 0.
        // The raw pulse count is kept, so nothing is lost if the threshold changes.
        if (lpm < l.MinDetectableFlowLpm) return (new Partial(pulses, 0m, 0m, null, k), null);
        return (new Partial(pulses, Round(liters, 3), Round(lpm, 3), null, k), null);
    }

    private static (Partial?, string?) Tank(ChannelInfo ch, decimal cm, IngestLimits l)
    {
        if (cm < l.MinDistanceCm || cm > l.MaxDistanceCm) return (null, "OUT_OF_RANGE");
        if (ch.TankHeightCm is not > 0 || ch.SensorOffsetCm is null || ch.TankCapacityLiters is not > 0)
            return (null, "TANK_GEOMETRY_MISSING");

        var waterHeight = ch.TankHeightCm.Value - (cm - ch.SensorOffsetCm.Value);
        var level = Math.Clamp(waterHeight / ch.TankHeightCm.Value * 100m, 0m, 100m);
        var volume = ch.TankCapacityLiters.Value * level / 100m;
        return (new Partial(cm, Round(level, 3), null, Round(volume, 2), null), null);
    }

    private static (Partial?, string?) Pump(ChannelInfo ch, decimal amps, IngestLimits l) =>
        amps < l.MinCurrentA || amps > l.MaxCurrentA
            ? (null, "OUT_OF_RANGE")
            : (new Partial(amps, Round(amps, 3), null, null, null,
                Round(amps, 3) >= (ch.PumpRunningAmps is > 0 ? ch.PumpRunningAmps.Value : DefaultPumpRunningAmps)), null);

    private static decimal Round(decimal v, int digits) => Math.Round(v, digits, MidpointRounding.AwayFromZero);
}
