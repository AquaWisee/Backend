using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Realtime;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Monitoring;

/// <summary>
/// Runs every rule_sweep_interval_s (15 s), PRD §6.3 step 4:
/// <list type="number">
/// <item>Device ONLINE/STALE → OFFLINE after missed heartbeats × heartbeat interval with no
/// message (2 × 30 s = 60 s; FR-1.12, O6). The last-will makes it immediate when the broker notices.</item>
/// <item>Channel OK → STALE after channel_stale_after_s without a reading (FR-2.3); a device
/// with a stale channel is STALE.</item>
/// <item>Time-based rules: flow episodes that stopped, pumps still running past the limit.</item>
/// <item>Once a day, retention (PRD §4.1): raw readings after reading_retention_days (90),
/// heartbeats after heartbeat_retention_days (7), ingest rejections after 30 days. Roll-ups,
/// alerts, work order history and the audit log are kept.</item>
/// </list>
/// </summary>
public sealed class MonitoringSweepService(IServiceScopeFactory scopes, SettingsService settings, MonitoringLock gate,
    ILogger<MonitoringSweepService> logger) : BackgroundService
{
    private const int RetentionBatch = 10_000;
    private DateTimeOffset _nextRetention = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the first MQTT messages (queued while the API was down) land before judging silence.
        await Delay(TimeSpan.FromSeconds(10), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            var interval = TimeSpan.FromSeconds(15);
            try
            {
                var s = await settings.AllAsync(stoppingToken);
                interval = TimeSpan.FromSeconds((double)Math.Clamp(SettingsService.Number(s, "rule_sweep_interval_s", 15), 5, 300));
                await TickAsync(DateTimeOffset.UtcNow, stoppingToken);
                if (DateTimeOffset.UtcNow >= _nextRetention)
                {
                    _nextRetention = DateTimeOffset.UtcNow.AddDays(1);
                    await RetentionAsync(DateTimeOffset.UtcNow, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Monitoring sweep failed; retrying next tick");
            }
            await Delay(interval, stoppingToken);
        }
    }

    public async Task TickAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AquawiseDbContext>();
        var live = sp.GetRequiredService<LiveEvents>();
        var rules = sp.GetRequiredService<RulesEngine>();
        var cfg = await sp.GetRequiredService<MonitoringConfigCache>().GetAsync(ct);

        var s = await settings.AllAsync(ct);
        var heartbeatS = SettingsService.Number(s, "heartbeat_interval_s", 30);
        var defaultMissed = SettingsService.Number(s, "offline_missed_heartbeats", 2);
        var staleBefore = now.AddSeconds((double)-SettingsService.Number(s, "channel_stale_after_s", 60));

        using (await gate.AcquireAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            var devices = await db.Devices
                .Include(d => d.Channels.Where(c => c.DeletedAt == null && c.Status == RecordStatus.Active))
                .Where(d => d.DeletedAt == null)
                .ToListAsync(ct);

            foreach (var device in devices)
            {
                foreach (var ch in device.Channels.Where(c => c.Health == ChannelHealth.Ok &&
                                                              (c.LastReadingAt is null || c.LastReadingAt < staleBefore)))
                {
                    ch.Health = ChannelHealth.Stale;
                    logger.LogInformation("{Device}/{Channel} is STALE", device.DeviceCode, ch.ChannelKey);
                }

                var missed = cfg.Rule(RuleTarget.Device, device.Id, AlertType.DeviceOffline)?.Params.MissedHeartbeats
                             ?? (int)defaultMissed;
                var offlineBefore = now.AddSeconds((double)(-missed * heartbeatS));
                var status = device.Status switch
                {
                    DeviceStatus.Offline => DeviceStatus.Offline,   // back only when a message arrives
                    _ when device.LastSeenAt is null || device.LastSeenAt < offlineBefore => DeviceStatus.Offline,
                    _ when device.Channels.Any(c => c.Health == ChannelHealth.Stale) => DeviceStatus.Stale,
                    _ => DeviceStatus.Online,
                };
                if (status == device.Status) continue;

                var from = device.Status;
                device.Status = status;
                logger.LogInformation("{Device} is {Status} (sweep)", device.DeviceCode, status);
                live.ToFacility(device.FacilityId, LiveEventNames.DeviceStatusChanged,
                    new DeviceStatusChanged(device.Id, device.DeviceCode, device.FacilityId, status, from, device.LastSeenAt));
                if (status == DeviceStatus.Offline)
                    await rules.OnDeviceStatusAsync(cfg, device, now, ct);
            }

            await rules.SweepAsync(cfg, now, staleBefore, ct);

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        await live.FlushAsync();
    }

    public async Task<int> RetentionAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AquawiseDbContext>();
        var s = await settings.AllAsync(ct);
        var readingDays = Math.Max(7, SettingsService.Number(s, "reading_retention_days", 90));
        var heartbeatDays = Math.Max(1, SettingsService.Number(s, "heartbeat_retention_days", 7));

        var deleted = await DeleteOlderAsync(db, "sensor_readings", "device_ts", now.AddDays((double)-readingDays), ct)
                    + await DeleteOlderAsync(db, "device_heartbeats", "received_at", now.AddDays((double)-heartbeatDays), ct)
                    + await DeleteOlderAsync(db, "ingest_rejections", "received_at", now.AddDays(-30), ct);
        if (deleted > 0) logger.LogInformation("Retention removed {Rows} old rows", deleted);
        return deleted;
    }

    // In batches, so a first run on a big table doesn't hold one long lock. Table and column are constants.
    private static async Task<int> DeleteOlderAsync(AquawiseDbContext db, string table, string column,
        DateTimeOffset before, CancellationToken ct)
    {
        int total = 0, batch;
        do
        {
            batch = await db.ExecuteAsync(
                $"DELETE FROM {table} WHERE id IN (SELECT id FROM {table} WHERE {column} < @before LIMIT {RetentionBatch})",
                ct, ("before", before));
            total += batch;
        } while (batch == RetentionBatch);
        return total;
    }

    private static Task Delay(TimeSpan delay, CancellationToken ct) =>
        Task.Delay(delay, ct).ContinueWith(_ => { }, CancellationToken.None);
}
