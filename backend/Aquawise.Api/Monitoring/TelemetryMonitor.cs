using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Ingestion;
using Aquawise.Api.Monitoring.Rules;
using Aquawise.Api.Readings;
using Aquawise.Api.Realtime;

namespace Aquawise.Api.Monitoring;

/// <summary>
/// What happens to each reading after it is stored (PRD §6.3 steps 2–3): roll-ups and pump
/// runs, the rules, and the live events for the dashboard. Called by ingestion inside the
/// message's transaction with only the readings that were actually inserted.
/// </summary>
public sealed class TelemetryMonitor(RollupWriter rollups, RulesEngine rules, MonitoringConfigCache configs,
    SettingsService settings, LiveEvents live)
{
    public async Task OnStoredAsync(Device device, IReadOnlyList<(ReadingRow Row, ChannelInfo Channel)> stored,
        decimal intervalS, DateTimeOffset receivedAt, CancellationToken ct)
    {
        if (stored.Count == 0) return;
        var cfg = await configs.GetAsync(ct);
        var tz = cfg.TimeZone(device.FacilityId);
        var staleAfterS = SettingsService.Number(await settings.AllAsync(ct), "channel_stale_after_s", 60);
        var staleBefore = receivedAt.AddSeconds((double)-staleAfterS);
        var facility = device.FacilityId;

        foreach (var (r, ch) in stored)
        {
            var equipment = cfg.EquipmentById(r.EquipmentId);
            live.ToFacility(facility, LiveEventNames.ReadingReceived, ReadingMapping.ToDto(r.ChannelId, ch.Key, ch.Type,
                r.ZoneId, r.EquipmentId, r.DeviceTs, r.Value, r.FlowLpm, r.VolumeLiters, ch.PumpRunningAmps,
                staleBefore));

            switch (ch.Type)
            {
                case ChannelType.Flow when cfg.Zone(r.ZoneId) is { } zone:
                {
                    var lpm = r.FlowLpm ?? 0m;
                    var todayLiters = await rollups.AddFlowAsync(zone.Id, r.DeviceTs, LocalTime.Date(r.DeviceTs, tz),
                        r.Value, lpm, intervalS, ct);
                    live.ToFacility(facility, LiveEventNames.ZoneFlowChanged,
                        new ZoneFlowChanged(zone.Id, facility, lpm, todayLiters, r.DeviceTs));
                    await rules.OnFlowAsync(cfg, zone, r.ChannelId, r.DeviceTs, lpm, todayLiters, ct);
                    break;
                }
                case ChannelType.TankLevel when equipment is not null:
                {
                    var (low, critical) = cfg.TankThresholds(equipment.Id);
                    live.ToFacility(facility, LiveEventNames.TankLevelChanged, new TankLevelChanged(equipment.Id,
                        facility, r.Value, r.VolumeLiters, RuleEvaluators.TankStateOf(r.Value, low, critical),
                        r.DeviceTs));
                    await rules.OnTankAsync(cfg, equipment, r.ChannelId, r.DeviceTs, r.Value, r.VolumeLiters, ct);
                    break;
                }
                case ChannelType.PumpCurrent when equipment is not null:
                {
                    var change = await rollups.ApplyPumpAsync(equipment.Id, r.ChannelId, r.DeviceTs,
                        r.PumpRunning == true, ct);
                    if (change.StartedAt is not null || change.Stopped)
                        live.ToFacility(facility, LiveEventNames.PumpStatusChanged, new PumpStatusChanged(equipment.Id,
                            facility, change.Stopped ? PumpStatus.Stopped : PumpStatus.Running, r.Value, r.DeviceTs));
                    await rules.OnPumpAsync(cfg, equipment, r.ChannelId, r.DeviceTs, r.Value, change, ct);
                    break;
                }
                case ChannelType.WaterContact:
                    await rules.OnWaterAsync(cfg, facility, ch, r.DeviceTs, r.Value >= 1m, ct);
                    break;
            }
        }
    }
}
