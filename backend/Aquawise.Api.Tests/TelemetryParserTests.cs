using System.Text;
using Aquawise.Api.Ingestion;

namespace Aquawise.Api.Tests;

public class TelemetryParserTests
{
    private static (TelemetryMessage? Msg, string? Reason) Parse(string json) =>
        TelemetryParser.Parse(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Parses_the_PRD_example_message()
    {
        // PRD §6.2 example (plus the "boot" counter from schema review D-3)
        var (msg, reason) = Parse("""
            {"seq": 10452, "boot": 7, "ts": "2026-12-02T06:15:05Z", "interval_s": 5,
             "flow": [{"ch": "F1", "pulses": 112}, {"ch": "F2", "pulses": 0}, {"ch": "F3", "pulses": 37}],
             "tank": [{"ch": "T1", "cm": 61.4}],
             "pump": [{"ch": "P1", "amps": 1.12}],
             "contact": [{"ch": "W1", "wet": false}]}
            """);

        Assert.Null(reason);
        Assert.NotNull(msg);
        Assert.Equal(10452, msg.Seq);
        Assert.Equal(7, msg.Boot);
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 6, 15, 5, TimeSpan.Zero), msg.DeviceTs);
        Assert.Equal(5m, msg.IntervalS);
        Assert.Equal(6, msg.Values.Count);
        Assert.Contains(new RawChannelValue("F1", ValueKind.Pulses, 112), msg.Values);
        Assert.Contains(new RawChannelValue("T1", ValueKind.Centimeters, 61.4m), msg.Values);
        Assert.Contains(new RawChannelValue("P1", ValueKind.Amps, 1.12m), msg.Values);
        Assert.Contains(new RawChannelValue("W1", ValueKind.Wet, 0m), msg.Values);
        Assert.Empty(msg.EntryErrors);
    }

    [Theory]
    [InlineData("{\"seq\": 1, broken", "MALFORMED_JSON")]
    [InlineData("[1,2,3]", "MALFORMED_JSON")]
    [InlineData("""{"ts":"2026-12-02T06:15:05Z","interval_s":5,"flow":[]}""", "MISSING_SEQ")]
    [InlineData("""{"seq":1,"interval_s":5,"flow":[]}""", "MISSING_TS")]
    [InlineData("""{"seq":1,"ts":"yesterday","interval_s":5,"flow":[]}""", "MISSING_TS")]
    [InlineData("""{"seq":1,"ts":"2026-12-02T06:15:05Z","flow":[]}""", "MISSING_INTERVAL")]
    [InlineData("""{"seq":1,"ts":"2026-12-02T06:15:05Z","interval_s":0,"flow":[]}""", "MISSING_INTERVAL")]
    [InlineData("""{"seq":1,"ts":"2026-12-02T06:15:05Z","interval_s":5}""", "NO_READINGS")]
    public void Rejects_bad_messages_with_a_reason(string json, string expected)
    {
        var (msg, reason) = Parse(json);
        Assert.Null(msg);
        Assert.Equal(expected, reason);
    }

    [Fact]
    public void A_bad_entry_does_not_reject_the_rest_of_the_message()
    {
        var (msg, _) = Parse("""
            {"seq":1,"ts":"2026-12-02T06:15:05Z","interval_s":5,
             "flow":[{"ch":"F1","pulses":-3},{"ch":"F2","pulses":10},{"pulses":4},{"ch":"F3"}]}
            """);

        Assert.NotNull(msg);
        Assert.Equal([new RawChannelValue("F2", ValueKind.Pulses, 10)], msg.Values);
        Assert.Contains(("F1", "INVALID_VALUE"), msg.EntryErrors);
        Assert.Contains((null, "MISSING_CHANNEL_KEY"), msg.EntryErrors);
        Assert.Contains(("F3", "MISSING_VALUE"), msg.EntryErrors);
    }

    [Fact]
    public void Timestamps_without_offset_are_treated_as_UTC()
    {
        var (msg, _) = Parse("""{"seq":1,"ts":"2026-12-02T06:15:05","interval_s":5,"contact":[{"ch":"w2","wet":true}]}""");
        Assert.Equal(TimeSpan.Zero, msg!.DeviceTs.Offset);
        Assert.Equal(6, msg.DeviceTs.Hour);
        Assert.Equal(new RawChannelValue("W2", ValueKind.Wet, 1), msg.Values.Single());   // key upper-cased
    }

    [Fact]
    public void Oversized_payload_is_rejected()
    {
        var (_, reason) = TelemetryParser.Parse(new byte[TelemetryParser.MaxPayloadBytes + 1]);
        Assert.Equal("PAYLOAD_TOO_LARGE", reason);
    }

    [Fact]
    public void Heartbeat_fields_are_optional()
    {
        var hb = TelemetryParser.ParseHeartbeat("""
            {"ts":"2026-12-02T06:15:05Z","fw":"0.1.0","ip":"192.168.8.21","rssi":-61,"uptime_s":3600,
             "free_heap":201344,"buffered":0,"dropped":2}
            """u8);
        Assert.Equal(new HeartbeatMessage("0.1.0", "192.168.8.21", -61, 3600, 201344, 0, 2), hb);

        Assert.Equal(new HeartbeatMessage(null, null, null, null, null, null, null), TelemetryParser.ParseHeartbeat("{}"u8));
        Assert.Null(TelemetryParser.ParseHeartbeat("not json"u8));
    }
}
