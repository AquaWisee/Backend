using Aquawise.Api.Data;
using Aquawise.Api.Ingestion;

namespace Aquawise.Api.Tests;

public class ReadingConverterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 6, 15, 7, TimeSpan.Zero);
    private static readonly DateTimeOffset Ts = new(2026, 12, 2, 6, 15, 5, TimeSpan.Zero);
    private static readonly Guid Kitchen = Guid.NewGuid();
    private static readonly Guid Tank = Guid.NewGuid();

    // The rig (002_seed_rig.sql): K 450, tank 30 cm high, sensor 25 cm above the full line, 20 L.
    private static readonly Dictionary<string, ChannelInfo> Channels = new()
    {
        ["F1"] = new(Guid.NewGuid(), "F1", ChannelType.Flow, Kitchen, null, 450m, null, null, null),
        ["F2"] = new(Guid.NewGuid(), "F2", ChannelType.Flow, Kitchen, null, 400m, null, null, null),
        ["T1"] = new(Guid.NewGuid(), "T1", ChannelType.TankLevel, null, Tank, null, 30m, 25m, 20m),
        ["P1"] = new(Guid.NewGuid(), "P1", ChannelType.PumpCurrent, null, Guid.NewGuid(), null, null, null, null),
        ["W1"] = new(Guid.NewGuid(), "W1", ChannelType.WaterContact, null, Tank, null, null, null, null),
    };

    private static ConversionResult Convert(decimal intervalS = 5m, DateTimeOffset? ts = null,
        params RawChannelValue[] values) =>
        ReadingConverter.Convert(new TelemetryMessage(42, 1, ts ?? Ts, intervalS, values, []), Channels,
            new IngestLimits(), Now);

    private static RawChannelValue Pulses(string ch, decimal p) => new(ch, ValueKind.Pulses, p);

    [Fact]
    public void Flow_converts_pulses_with_the_channels_K_factor()
    {
        // 450 pulses in 60 s at K=450: 1 L, 1 L/min (exactly the minimum detectable flow)
        var r = Convert(60m, null, Pulses("F1", 450)).Readings.Single();
        Assert.Equal(450m, r.RawValue);
        Assert.Equal(1.000m, r.Value);
        Assert.Equal(1.000m, r.FlowLpm);
        Assert.Equal(450m, r.KFactorUsed);
        Assert.Equal(Kitchen, r.ZoneId);
        Assert.Equal(Ts, r.DeviceTs);
    }

    [Fact]
    public void Flow_uses_the_calibrated_K_not_the_nominal_one()
    {
        // F2 was calibrated to K=400: 112 pulses = 0.28 L; over 5 s = 3.36 L/min
        var r = Convert(5m, null, Pulses("F2", 112)).Readings.Single();
        Assert.Equal(0.280m, r.Value);
        Assert.Equal(3.360m, r.FlowLpm);
        Assert.Equal(400m, r.KFactorUsed);
    }

    [Fact]
    public void Flow_below_the_minimum_detectable_rate_is_recorded_as_zero_but_keeps_raw_pulses()
    {
        // 30 pulses in 5 s at K=450 = 0.8 L/min < 1.0 (§4.1)
        var r = Convert(5m, null, Pulses("F1", 30)).Readings.Single();
        Assert.Equal(0m, r.Value);
        Assert.Equal(0m, r.FlowLpm);
        Assert.Equal(30m, r.RawValue);
    }

    [Fact]
    public void Flow_above_35_L_per_min_is_rejected()
    {
        // 1400 pulses in 5 s at K=450 = 37.3 L/min (FR-1.8)
        var result = Convert(5m, null, Pulses("F1", 1400));
        Assert.Empty(result.Readings);
        Assert.Equal([("F1", "OUT_OF_RANGE")], result.Rejections);
    }

    [Theory]
    [InlineData(25.0, 100.000, 20.00)]   // water at the full line
    [InlineData(40.0, 50.000, 10.00)]    // 15 cm below full in a 30 cm tank
    [InlineData(55.0, 0.000, 0.00)]      // empty
    [InlineData(60.0, 0.000, 0.00)]      // below the bottom (echo off the floor): clamped
    [InlineData(21.0, 100.000, 20.00)]   // above the full line: clamped
    public void Tank_distance_becomes_level_and_volume(double cm, double level, double liters)
    {
        var r = Convert(5m, null, new RawChannelValue("T1", ValueKind.Centimeters, (decimal)cm)).Readings.Single();
        Assert.Equal((decimal)cm, r.RawValue);
        Assert.Equal((decimal)level, r.Value);
        Assert.Equal((decimal)liters, r.VolumeLiters);
        Assert.Equal(Tank, r.EquipmentId);
    }

    [Theory]
    [InlineData(19.9)]
    [InlineData(450.1)]
    public void Tank_distance_outside_the_sensor_range_is_rejected(double cm)
    {
        var result = Convert(5m, null, new RawChannelValue("T1", ValueKind.Centimeters, (decimal)cm));
        Assert.Equal([("T1", "OUT_OF_RANGE")], result.Rejections);
    }

    [Fact]
    public void Pump_current_and_water_contact_pass_through()
    {
        var result = Convert(5m, null,
            new RawChannelValue("P1", ValueKind.Amps, 1.12m),
            new RawChannelValue("W1", ValueKind.Wet, 1m));
        Assert.Equal(1.12m, result.Readings[0].Value);
        Assert.Equal(1m, result.Readings[1].Value);
        Assert.Empty(result.Rejections);
    }

    [Theory]
    [InlineData(0.05, false)]
    [InlineData(0.30, true)]   // at the 0.30 A default counts as running (PRD §4.1 / D2)
    [InlineData(1.12, true)]
    public void Pump_running_flag_uses_the_running_amps(decimal amps, bool running)
    {
        var result = Convert(5m, null, new RawChannelValue("P1", ValueKind.Amps, amps));
        Assert.Equal(running, result.Readings.Single().PumpRunning);
        Assert.Null(result.Readings.Single().FlowLpm);
    }

    [Fact]
    public void Pump_current_above_5_A_is_rejected()
    {
        var result = Convert(5m, null, new RawChannelValue("P1", ValueKind.Amps, 5.5m));
        Assert.Equal([("P1", "OUT_OF_RANGE")], result.Rejections);
    }

    [Fact]
    public void Unknown_channels_and_wrong_arrays_are_rejected_per_channel()
    {
        var result = Convert(5m, null,
            Pulses("F9", 10),                                       // not registered
            new RawChannelValue("T1", ValueKind.Pulses, 10),        // tank key in the flow array
            Pulses("F1", 112));
        Assert.Single(result.Readings);
        Assert.Contains(("F9", "UNKNOWN_CHANNEL"), result.Rejections);
        Assert.Contains(("T1", "CHANNEL_TYPE_MISMATCH"), result.Rejections);
    }

    [Fact]
    public void A_clock_far_ahead_rejects_the_whole_message()
    {
        var result = Convert(5m, Now.AddMinutes(5), Pulses("F1", 10));
        Assert.Equal("CLOCK_AHEAD", result.MessageRejection);
        Assert.Empty(result.Readings);
    }

    [Fact]
    public void Buffered_readings_from_a_3_minute_outage_are_accepted_with_their_original_time()
    {
        // US-20: readings sent after reconnect keep their device timestamp
        var buffered = Now.AddMinutes(-3);
        var r = Convert(5m, buffered, Pulses("F1", 112)).Readings.Single();
        Assert.Equal(buffered, r.DeviceTs);
    }

    [Fact]
    public void Readings_older_than_the_backlog_limit_are_rejected()
    {
        var result = Convert(5m, Now.AddDays(-2), Pulses("F1", 10));
        Assert.Equal("TOO_OLD", result.MessageRejection);
    }
}
