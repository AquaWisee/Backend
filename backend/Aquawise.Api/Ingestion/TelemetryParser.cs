using System.Globalization;
using System.Text.Json;

namespace Aquawise.Api.Ingestion;

// PRD §6.2 telemetry message:
// {"seq":10452,"boot":7,"ts":"2026-12-02T06:15:05Z","interval_s":5.003,
//  "flow":[{"ch":"F1","pulses":112}], "tank":[{"ch":"T1","cm":61.4}],
//  "pump":[{"ch":"P1","amps":1.12}],  "contact":[{"ch":"W1","wet":false}]}

public enum ValueKind { Pulses, Centimeters, Amps, Wet }

/// <summary>One channel value as sent by the node, before conversion.</summary>
public sealed record RawChannelValue(string ChannelKey, ValueKind Kind, decimal Value);

public sealed record TelemetryMessage(long Seq, int? Boot, DateTimeOffset DeviceTs, decimal IntervalS,
    IReadOnlyList<RawChannelValue> Values, IReadOnlyList<(string? ChannelKey, string Reason)> EntryErrors);

public sealed record HeartbeatMessage(string? FirmwareVersion, string? Ip, short? Rssi, int? UptimeS, int? FreeHeap,
    int? Buffered, long? Dropped);

public static class TelemetryParser
{
    public const int MaxPayloadBytes = 16 * 1024;

    /// <summary>Parses a telemetry payload. Message-level problems return a reason code (FR-1.8);
    /// a bad single entry is reported in EntryErrors and the rest of the message is kept.</summary>
    public static (TelemetryMessage? Message, string? Reason) Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayloadBytes) return (null, "PAYLOAD_TOO_LARGE");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(payload.ToArray()); }
        catch (JsonException) { return (null, "MALFORMED_JSON"); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "MALFORMED_JSON");

            if (!root.TryGetProperty("seq", out var seqEl) || !seqEl.TryGetInt64(out var seq) || seq < 0)
                return (null, "MISSING_SEQ");
            if (!root.TryGetProperty("ts", out var tsEl) || tsEl.ValueKind != JsonValueKind.String ||
                !DateTimeOffset.TryParse(tsEl.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var ts))
                return (null, "MISSING_TS");
            if (!root.TryGetProperty("interval_s", out var ivEl) || !ivEl.TryGetDecimal(out var interval) ||
                interval <= 0 || interval > 86_400)
                return (null, "MISSING_INTERVAL");

            int? boot = root.TryGetProperty("boot", out var bootEl) && bootEl.TryGetInt32(out var b) ? b : null;

            var values = new List<RawChannelValue>();
            var errors = new List<(string?, string)>();
            ReadArray(root, "flow", ValueKind.Pulses, "pulses", values, errors);
            ReadArray(root, "tank", ValueKind.Centimeters, "cm", values, errors);
            ReadArray(root, "pump", ValueKind.Amps, "amps", values, errors);
            ReadArray(root, "contact", ValueKind.Wet, "wet", values, errors);

            if (values.Count == 0 && errors.Count == 0) return (null, "NO_READINGS");
            return (new TelemetryMessage(seq, boot, ts.ToUniversalTime(), interval, values, errors), null);
        }
    }

    private static void ReadArray(JsonElement root, string name, ValueKind kind, string field,
        List<RawChannelValue> values, List<(string?, string)> errors)
    {
        if (!root.TryGetProperty(name, out var arr)) return;
        if (arr.ValueKind != JsonValueKind.Array) { errors.Add((null, $"INVALID_{name.ToUpperInvariant()}_ARRAY")); return; }

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("ch", out var chEl) || chEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(chEl.GetString()))
            {
                errors.Add((null, "MISSING_CHANNEL_KEY"));
                continue;
            }
            var ch = chEl.GetString()!.Trim().ToUpperInvariant();

            if (!item.TryGetProperty(field, out var v)) { errors.Add((ch, "MISSING_VALUE")); continue; }

            decimal? value = kind switch
            {
                ValueKind.Wet => v.ValueKind switch
                {
                    JsonValueKind.True => 1m,
                    JsonValueKind.False => 0m,
                    _ => null,
                },
                ValueKind.Pulses => v.TryGetInt64(out var p) && p >= 0 ? p : null,
                _ => v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : null,
            };
            if (value is null) errors.Add((ch, "INVALID_VALUE"));
            else values.Add(new RawChannelValue(ch, kind, value.Value));
        }
    }

    /// <summary>Heartbeat fields are all optional; unknown fields are ignored.</summary>
    public static HeartbeatMessage? ParseHeartbeat(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayloadBytes) return null;
        try
        {
            using var doc = JsonDocument.Parse(payload.ToArray());
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            return new HeartbeatMessage(
                Str(r, "fw", 20), Str(r, "ip", 45),
                r.TryGetProperty("rssi", out var rssi) && rssi.TryGetInt16(out var rs) ? rs : null,
                Int(r, "uptime_s"), Int(r, "free_heap"), Int(r, "buffered"),
                r.TryGetProperty("dropped", out var dr) && dr.TryGetInt64(out var d) ? d : null);
        }
        catch (JsonException) { return null; }

        static string? Str(JsonElement r, string name, int max) =>
            r.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String && e.GetString() is { } s
                ? (s.Length > max ? s[..max] : s)
                : null;

        static int? Int(JsonElement r, string name) =>
            r.TryGetProperty(name, out var e) && e.TryGetInt64(out var v) ? (int)Math.Clamp(v, int.MinValue, int.MaxValue) : null;
    }
}
