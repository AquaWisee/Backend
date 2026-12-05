using System.Text;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Monitoring;
using Aquawise.Api.Realtime;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Ingestion;

/// <summary>
/// Handles one MQTT message: aquawise/{deviceCode}/{telemetry|heartbeat|status}.
/// Every message is either stored or logged in ingest_rejections with a reason
/// (FR-1.8, NFR-7). Never throws for bad input.
///
/// Stored readings then go through <see cref="TelemetryMonitor"/> (roll-ups, pump runs,
/// rules) in the same transaction. Live events are sent only after it commits.
/// </summary>
public sealed class IngestionProcessor(AquawiseDbContext db, SettingsService settings, MonitoringLock gate,
    MonitoringConfigCache configs, TelemetryMonitor monitor, RulesEngine rules, LiveEvents live,
    ILogger<IngestionProcessor> logger)
{
    private const int MaxStoredPayloadChars = 4000;

    public async Task ProcessAsync(string topic, ReadOnlyMemory<byte> payload, DateTimeOffset receivedAt,
        CancellationToken ct)
    {
        // One message at a time against rule_states / pump_runs / device status, shared with the sweep.
        using (await gate.AcquireAsync(ct))
        {
            await ProcessLockedAsync(topic, payload, receivedAt, ct);
        }
        await live.FlushAsync();
    }

    private async Task ProcessLockedAsync(string topic, ReadOnlyMemory<byte> payload, DateTimeOffset receivedAt,
        CancellationToken ct)
    {
        var parts = topic.Split('/');
        if (parts.Length != 3 || parts[0] != "aquawise")
        {
            await RejectAsync(null, null, topic, payload, "BAD_TOPIC", receivedAt, ct);
            return;
        }
        var (deviceCode, kind) = (parts[1], parts[2]);

        if (kind == "config") return;   // our own retained config messages

        var device = await db.Devices
            .Include(d => d.Channels.Where(c => c.DeletedAt == null && c.Status == RecordStatus.Active))
            .ThenInclude(c => c.Equipment)
            .SingleOrDefaultAsync(d => d.DeviceCode == deviceCode && d.DeletedAt == null, ct);

        if (device is null)
        {
            await RejectAsync(deviceCode, null, topic, payload, "UNKNOWN_DEVICE", receivedAt, ct);
            return;
        }

        switch (kind)
        {
            case "telemetry": await TelemetryAsync(device, topic, payload, receivedAt, ct); break;
            case "heartbeat": await HeartbeatAsync(device, topic, payload, receivedAt, ct); break;
            case "status": await StatusAsync(device, topic, payload, receivedAt, ct); break;
            default: await RejectAsync(deviceCode, null, topic, payload, "BAD_TOPIC", receivedAt, ct); break;
        }
    }

    // ------------------------------------------------------------------ telemetry
    private async Task TelemetryAsync(Device device, string topic, ReadOnlyMemory<byte> payload,
        DateTimeOffset receivedAt, CancellationToken ct)
    {
        var (msg, reason) = TelemetryParser.Parse(payload.Span);
        if (msg is null)
        {
            await RejectAsync(device.DeviceCode, null, topic, payload, reason!, receivedAt, ct);
            return;
        }

        var channels = device.Channels.ToDictionary(c => c.ChannelKey, c => new ChannelInfo(
            c.Id, c.ChannelKey, c.Type, c.ZoneId, c.EquipmentId, c.ActiveKFactor,
            c.Equipment?.TankHeightCm, c.Equipment?.SensorOffsetCm, c.Equipment?.TankCapacityLiters,
            c.Equipment?.PumpRunningAmps));

        var result = ReadingConverter.Convert(msg, channels, await LimitsAsync(ct), receivedAt);
        if (result.MessageRejection is { } whole)
        {
            await RejectAsync(device.DeviceCode, null, topic, payload, whole, receivedAt, ct);
            return;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var stored = new HashSet<Guid>();
        var storedRows = new List<(ReadingRow, ChannelInfo)>();
        foreach (var r in result.Readings)
        {
            // NFR-6: a reading is never stored twice. A resent buffered message
            // (same channel + device timestamp) is skipped and logged.
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO sensor_readings
                  (channel_id, zone_id, equipment_id, seq, device_ts, received_at,
                   raw_value, value, flow_lpm, volume_liters, k_factor_used)
                VALUES ({r.ChannelId}, {r.ZoneId}, {r.EquipmentId}, {r.Seq}, {r.DeviceTs}, {receivedAt},
                        {r.RawValue}, {r.Value}, {r.FlowLpm}, {r.VolumeLiters}, {r.KFactorUsed})
                ON CONFLICT (channel_id, device_ts) DO NOTHING
                """, ct);
            var info = channels.Values.First(c => c.Id == r.ChannelId);
            if (inserted == 1)
            {
                stored.Add(r.ChannelId);
                storedRows.Add((r, info));
            }
            else AddRejection(device.DeviceCode, info.Key, topic, payload, "DUPLICATE_READING", receivedAt);
        }

        foreach (var (key, why) in result.Rejections)
            AddRejection(device.DeviceCode, key, topic, payload, why, receivedAt);

        foreach (var ch in device.Channels.Where(c => stored.Contains(c.Id)))
        {
            if (ch.LastReadingAt is null || msg.DeviceTs > ch.LastReadingAt) ch.LastReadingAt = msg.DeviceTs;
            ch.Health = ChannelHealth.Ok;
        }
        await MarkSeenAsync(device, receivedAt, ct);

        // FR-1.11 roll-ups, FR-4.7 pump runs, F3/F4 rules: only for readings stored just now (NFR-6).
        await monitor.OnStoredAsync(device, storedRows, msg.IntervalS, receivedAt, ct);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        logger.LogDebug("{Device} seq {Seq}: {Stored} stored, {Rejected} rejected",
            device.DeviceCode, msg.Seq, stored.Count, result.Rejections.Count);
    }

    // ------------------------------------------------------------------ heartbeat
    private async Task HeartbeatAsync(Device device, string topic, ReadOnlyMemory<byte> payload,
        DateTimeOffset receivedAt, CancellationToken ct)
    {
        var hb = TelemetryParser.ParseHeartbeat(payload.Span);
        if (hb is null)
        {
            await RejectAsync(device.DeviceCode, null, topic, payload, "MALFORMED_JSON", receivedAt, ct);
            return;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.DeviceHeartbeats.Add(new DeviceHeartbeat
        {
            DeviceId = device.Id,
            ReceivedAt = receivedAt,
            Rssi = hb.Rssi,
            UptimeS = hb.UptimeS,
            FreeHeap = hb.FreeHeap,
            FirmwareVersion = hb.FirmwareVersion,
            IpAddress = hb.Ip,
        });
        device.FirmwareVersion = hb.FirmwareVersion ?? device.FirmwareVersion;
        device.IpAddress = hb.Ip ?? device.IpAddress;
        device.Rssi = hb.Rssi ?? device.Rssi;
        device.LastHeartbeatAt = receivedAt;
        await MarkSeenAsync(device, receivedAt, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        if (hb.Dropped is > 0)
            logger.LogWarning("{Device} reports {Dropped} telemetry messages dropped from its buffer",
                device.DeviceCode, hb.Dropped);
    }

    // ------------------------------------------------------------------ status (online / LWT offline)
    private async Task StatusAsync(Device device, string topic, ReadOnlyMemory<byte> payload,
        DateTimeOffset receivedAt, CancellationToken ct)
    {
        var text = Encoding.UTF8.GetString(payload.Span).Trim().ToLowerInvariant();
        if (text is not ("online" or "offline"))
        {
            await RejectAsync(device.DeviceCode, null, topic, payload, "BAD_STATUS", receivedAt, ct);
            return;
        }

        // A status change can raise or clear DEVICE_OFFLINE: device, rule state and alert commit together.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        switch (text)
        {
            case "online":
                await MarkSeenAsync(device, receivedAt, ct);
                break;
            case "offline":   // retained last-will: OFFLINE immediately (FR-1.12, O6)
                if (device.Status != DeviceStatus.Offline)
                    logger.LogInformation("{Device} is OFFLINE (last-will)", device.DeviceCode);
                await SetStatusAsync(device, DeviceStatus.Offline, receivedAt, ct);
                break;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    // ------------------------------------------------------------------ helpers
    /// <summary>
    /// Any message proves the node is alive. It is ONLINE, or STALE while one of its active
    /// channels has no recent reading (the sweep marks channels STALE; a stored reading marks
    /// its channel OK again).
    /// </summary>
    private async Task MarkSeenAsync(Device device, DateTimeOffset at, CancellationToken ct)
    {
        device.LastSeenAt = at;
        var status = device.Channels.Any(c => c.Health == ChannelHealth.Stale) ? DeviceStatus.Stale : DeviceStatus.Online;
        if (device.Status != DeviceStatus.Online && status == DeviceStatus.Online)
            logger.LogInformation("{Device} is ONLINE", device.DeviceCode);
        await SetStatusAsync(device, status, at, ct);
    }

    private async Task SetStatusAsync(Device device, DeviceStatus status, DateTimeOffset at, CancellationToken ct)
    {
        if (device.Status == status) return;
        var from = device.Status;
        device.Status = status;
        live.ToFacility(device.FacilityId, LiveEventNames.DeviceStatusChanged,
            new DeviceStatusChanged(device.Id, device.DeviceCode, device.FacilityId, status, from, device.LastSeenAt));
        if (from == DeviceStatus.Offline || status == DeviceStatus.Offline)
            await rules.OnDeviceStatusAsync(await configs.GetAsync(ct), device, at, ct);
    }

    private async Task<IngestLimits> LimitsAsync(CancellationToken ct)
    {
        var s = await settings.AllAsync(ct);
        var d = new IngestLimits();
        return new IngestLimits(
            DefaultKFactor: SettingsService.Number(s, "default_k_factor", d.DefaultKFactor),
            MinDetectableFlowLpm: SettingsService.Number(s, "min_detectable_flow_lpm", d.MinDetectableFlowLpm),
            MaxFlowLpm: SettingsService.Number(s, "ingest_max_flow_lpm", d.MaxFlowLpm),
            MinDistanceCm: SettingsService.Number(s, "ingest_distance_cm", "min", d.MinDistanceCm),
            MaxDistanceCm: SettingsService.Number(s, "ingest_distance_cm", "max", d.MaxDistanceCm),
            MinCurrentA: SettingsService.Number(s, "ingest_current_a", "min", d.MinCurrentA),
            MaxCurrentA: SettingsService.Number(s, "ingest_current_a", "max", d.MaxCurrentA),
            MaxClockSkewS: (int)SettingsService.Number(s, "ingest_max_clock_skew_s", d.MaxClockSkewS),
            MaxBacklogS: (int)SettingsService.Number(s, "ingest_max_backlog_s", d.MaxBacklogS));
    }

    private void AddRejection(string? deviceCode, string? channelKey, string topic, ReadOnlyMemory<byte> payload,
        string reason, DateTimeOffset receivedAt)
    {
        var text = Encoding.UTF8.GetString(payload.Span);
        db.IngestRejections.Add(new IngestRejection
        {
            DeviceCode = deviceCode?.Length > 30 ? deviceCode[..30] : deviceCode,
            ChannelKey = channelKey?.Length > 8 ? channelKey[..8] : channelKey,
            Topic = topic.Length > 120 ? topic[..120] : topic,
            Payload = text.Length > MaxStoredPayloadChars ? text[..MaxStoredPayloadChars] : text,
            Reason = reason,
            ReceivedAt = receivedAt,
        });
    }

    private async Task RejectAsync(string? deviceCode, string? channelKey, string topic, ReadOnlyMemory<byte> payload,
        string reason, DateTimeOffset receivedAt, CancellationToken ct)
    {
        logger.LogWarning("Rejected MQTT message on {Topic}: {Reason}", topic, reason);
        AddRejection(deviceCode, channelKey, topic, payload, reason, receivedAt);
        await db.SaveChangesAsync(ct);
    }
}
