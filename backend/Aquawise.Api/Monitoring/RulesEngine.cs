using System.Globalization;
using System.Text.Json;
using Aquawise.Api.Alerts;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Ingestion;
using Aquawise.Api.Monitoring.Rules;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Monitoring;

/// <summary>
/// Runs the rules (PRD §6.3) for new readings and on the sweep tick. For each enabled rule
/// of the target it loads rule_states, runs the pure evaluator, saves the new state and
/// turns the outcome into an alert call. Runs inside the caller's transaction, under
/// <see cref="MonitoringLock"/>; the caller saves and commits.
/// </summary>
public sealed class RulesEngine(AquawiseDbContext db, AlertService alerts)
{
    // ------------------------------------------------------------------ zone flow
    /// <summary>CONTINUOUS_FLOW, AFTER_HOURS_FLOW and HIGH_CONSUMPTION for one stored FLOW reading.</summary>
    public async Task OnFlowAsync(MonitoringConfig cfg, ZoneConfig zone, Guid channelId, DateTimeOffset ts,
        decimal flowLpm, decimal todayLiters, CancellationToken ct)
    {
        var tz = cfg.TimeZone(zone.FacilityId);

        if (cfg.Rule(RuleTarget.Zone, zone.Id, AlertType.ContinuousFlow) is { } cont)
        {
            var p = cont.Params;
            var minutes = p.Minutes ?? RuleDefaults.ContinuousMinutes;
            var minFlow = p.MinFlowLpm ?? RuleDefaults.MinFlowLpm;
            var s = await LoadAsync(RuleTarget.Zone, zone.Id, AlertType.ContinuousFlow, new FlowEpisodeState(), ct);
            var (next, outcome) = RuleEvaluators.SustainedFlow(s, ts, flowLpm >= minFlow,
                TimeSpan.FromMinutes(minutes), TimeSpan.FromMinutes(p.BreakMinutes ?? RuleDefaults.BreakMinutes));
            await SaveAsync(RuleTarget.Zone, zone.Id, AlertType.ContinuousFlow, next, ct);
            await ApplyAsync(outcome, new AlertSignal(zone.FacilityId, AlertType.ContinuousFlow, cont.Severity,
                zone.Id, null, null, channelId,
                $"Possible leak: continuous flow in {zone.Name} for over {minutes} min",
                next.FlowStartedAt ?? ts, SeenOrStopped(outcome, s, ts),
                new Dictionary<string, object?>
                {
                    ["flow_lpm"] = flowLpm, ["min_flow_lpm"] = minFlow, ["minutes"] = minutes,
                    ["flow_started_at"] = next.FlowStartedAt,
                }), ct);
        }

        if (zone.QuietHoursStart is not null && cfg.Rule(RuleTarget.Zone, zone.Id, AlertType.AfterHoursFlow) is { } after)
        {
            var p = after.Params;
            var minutes = p.Minutes ?? RuleDefaults.AfterHoursMinutes;
            var minFlow = p.MinFlowLpm ?? RuleDefaults.MinFlowLpm;
            var local = TimeOnly.FromDateTime(LocalTime.Local(ts, tz));
            var inQuiet = LocalTime.InQuietHours(local, zone.QuietHoursStart, zone.QuietHoursEnd);
            var s = await LoadAsync(RuleTarget.Zone, zone.Id, AlertType.AfterHoursFlow, new FlowEpisodeState(), ct);
            var (next, outcome) = RuleEvaluators.AfterHoursFlow(s, ts, flowLpm >= minFlow, inQuiet,
                TimeSpan.FromMinutes(minutes), TimeSpan.FromMinutes(p.BreakMinutes ?? RuleDefaults.BreakMinutes));
            await SaveAsync(RuleTarget.Zone, zone.Id, AlertType.AfterHoursFlow, next, ct);
            await ApplyAsync(outcome, new AlertSignal(zone.FacilityId, AlertType.AfterHoursFlow, after.Severity,
                zone.Id, null, null, channelId,
                $"Possible leak: water flowing in {zone.Name} during quiet hours ({Hhmm(zone.QuietHoursStart)}–{Hhmm(zone.QuietHoursEnd)})",
                next.FlowStartedAt ?? ts, SeenOrStopped(outcome, s, ts),
                new Dictionary<string, object?>
                {
                    ["flow_lpm"] = flowLpm, ["min_flow_lpm"] = minFlow, ["minutes"] = minutes,
                    ["quiet_hours_start"] = Hhmm(zone.QuietHoursStart), ["quiet_hours_end"] = Hhmm(zone.QuietHoursEnd),
                    ["flow_started_at"] = next.FlowStartedAt,
                }), ct);
        }

        if (zone.DailyLimitLiters is { } limit && cfg.Rule(RuleTarget.Zone, zone.Id, AlertType.HighConsumption) is { } high)
        {
            var today = LocalTime.Date(ts, tz);
            var s = await LoadAsync(RuleTarget.Zone, zone.Id, AlertType.HighConsumption, new DailyState(), ct);
            var (next, outcome) = RuleEvaluators.HighConsumption(s, today, todayLiters, limit);
            await SaveAsync(RuleTarget.Zone, zone.Id, AlertType.HighConsumption, next, ct);
            await ApplyAsync(outcome, new AlertSignal(zone.FacilityId, AlertType.HighConsumption, high.Severity,
                zone.Id, null, null, channelId,
                $"High water use in {zone.Name}: over the {limit:0.##} L daily limit",
                ts, ts,
                new Dictionary<string, object?>
                {
                    ["liters_today"] = todayLiters, ["daily_limit_liters"] = limit,
                    ["local_date"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                }), ct);
        }
    }

    // ------------------------------------------------------------------ water contact
    /// <summary>WATER_DETECTED for every target of the channel that has the rule (zone and/or equipment).</summary>
    public async Task OnWaterAsync(MonitoringConfig cfg, Guid facilityId, ChannelInfo ch, DateTimeOffset ts, bool wet,
        CancellationToken ct)
    {
        var targets = new List<(RuleTarget Type, Guid Id, string Where, Guid? Zone, Guid? Equipment)>();
        if (cfg.Zone(ch.ZoneId) is { } zone)
            targets.Add((RuleTarget.Zone, zone.Id, $"in {zone.Name}", zone.Id, null));
        if (cfg.EquipmentById(ch.EquipmentId) is { } eq)
            targets.Add((RuleTarget.Equipment, eq.Id, $"near {eq.Name}", eq.ZoneId, eq.Id));

        foreach (var t in targets)
        {
            if (cfg.Rule(t.Type, t.Id, AlertType.WaterDetected) is not { } rule) continue;
            var needed = rule.Params.ConsecutiveWet ?? RuleDefaults.ConsecutiveWet;
            var s = await LoadAsync(t.Type, t.Id, AlertType.WaterDetected, new WetState(), ct);
            var (next, outcome) = RuleEvaluators.WaterDetected(s, wet, needed);
            await SaveAsync(t.Type, t.Id, AlertType.WaterDetected, next, ct);
            await ApplyAsync(outcome, new AlertSignal(facilityId, AlertType.WaterDetected, rule.Severity,
                t.Zone, t.Equipment, null, ch.Id,
                $"Possible leak: water detected {t.Where} (sensor {ch.Key})", ts, ts,
                new Dictionary<string, object?> { ["channel_key"] = ch.Key, ["consecutive_wet"] = needed }), ct);
        }
    }

    // ------------------------------------------------------------------ tank
    public async Task OnTankAsync(MonitoringConfig cfg, EquipmentConfig tank, Guid channelId, DateTimeOffset ts,
        decimal levelPct, decimal? volumeLiters, CancellationToken ct)
    {
        foreach (var (type, fallback, label) in new[]
                 {
                     (AlertType.LowTank, RuleDefaults.LowTankPct, "low"),
                     (AlertType.CriticalTank, RuleDefaults.CriticalTankPct, "critically low"),
                 })
        {
            if (cfg.Rule(RuleTarget.Equipment, tank.Id, type) is not { } rule) continue;
            var threshold = rule.Params.LevelPct ?? fallback;
            var s = await LoadAsync(RuleTarget.Equipment, tank.Id, type, new LevelState(), ct);
            var (next, outcome) = RuleEvaluators.TankLevel(s, levelPct, threshold);
            await SaveAsync(RuleTarget.Equipment, tank.Id, type, next, ct);
            await ApplyAsync(outcome, new AlertSignal(tank.FacilityId, type, rule.Severity, tank.ZoneId, tank.Id, null,
                channelId, $"{tank.Name} is {label}: {levelPct:0.#}% (threshold {threshold:0.#}%)", ts, ts,
                new Dictionary<string, object?>
                {
                    ["level_pct"] = levelPct, ["volume_liters"] = volumeLiters, ["threshold_pct"] = threshold,
                }), ct);
        }
    }

    // ------------------------------------------------------------------ pump
    public async Task OnPumpAsync(MonitoringConfig cfg, EquipmentConfig pump, Guid channelId, DateTimeOffset ts,
        decimal amps, RollupWriter.PumpChange change, CancellationToken ct)
    {
        await PumpLongRunAsync(cfg, pump, channelId, change.OpenRunStartedAt, ts, amps, ct);

        if (change.StartedAt is { } started &&
            cfg.Rule(RuleTarget.Equipment, pump.Id, AlertType.PumpShortCycling) is { } rule)
        {
            var max = rule.Params.MaxStarts ?? RuleDefaults.ShortCycleMaxStarts;
            var window = rule.Params.WindowMinutes ?? RuleDefaults.ShortCycleWindowMinutes;
            var s = await LoadAsync(RuleTarget.Equipment, pump.Id, AlertType.PumpShortCycling, new CyclingState(), ct);
            var (next, outcome) = RuleEvaluators.PumpShortCycling(s, started, ts, max, TimeSpan.FromMinutes(window));
            await SaveAsync(RuleTarget.Equipment, pump.Id, AlertType.PumpShortCycling, next, ct);
            await ApplyAsync(outcome, new AlertSignal(pump.FacilityId, AlertType.PumpShortCycling, rule.Severity,
                pump.ZoneId, pump.Id, null, channelId,
                $"{pump.Name} is starting and stopping too often ({next.Starts?.Count} starts in {window} min)",
                next.Starts?.FirstOrDefault() ?? ts, ts,
                new Dictionary<string, object?>
                {
                    ["starts"] = next.Starts?.Count, ["max_starts"] = max, ["window_minutes"] = window,
                }), ct);
        }
    }

    private async Task PumpLongRunAsync(MonitoringConfig cfg, EquipmentConfig pump, Guid? channelId,
        DateTimeOffset? runStartedAt, DateTimeOffset now, decimal? amps, CancellationToken ct)
    {
        if (cfg.Rule(RuleTarget.Equipment, pump.Id, AlertType.PumpLongRun) is not { } rule) return;
        var minutes = rule.Params.Minutes ?? RuleDefaults.PumpLongRunMinutes;
        var s = await LoadAsync(RuleTarget.Equipment, pump.Id, AlertType.PumpLongRun, new PumpRunState(), ct);
        var (next, outcome) = RuleEvaluators.PumpLongRun(s, runStartedAt, now, TimeSpan.FromMinutes(minutes));
        await SaveAsync(RuleTarget.Equipment, pump.Id, AlertType.PumpLongRun, next, ct);
        await ApplyAsync(outcome, new AlertSignal(pump.FacilityId, AlertType.PumpLongRun, rule.Severity,
            pump.ZoneId, pump.Id, null, channelId,
            $"{pump.Name} has been running for over {minutes} min", runStartedAt ?? now, now,
            new Dictionary<string, object?>
            {
                ["run_started_at"] = runStartedAt, ["minutes"] = minutes, ["amps"] = amps,
            }), ct);
    }

    // ------------------------------------------------------------------ device
    /// <summary>DEVICE_OFFLINE on a status change (sweep timeout or last-will), cleared when the device is back.</summary>
    public async Task OnDeviceStatusAsync(MonitoringConfig cfg, Device device, DateTimeOffset at, CancellationToken ct)
    {
        if (cfg.Rule(RuleTarget.Device, device.Id, AlertType.DeviceOffline) is not { } rule) return;
        var offline = device.Status == DeviceStatus.Offline;
        var s = await LoadAsync(RuleTarget.Device, device.Id, AlertType.DeviceOffline, new OfflineState(), ct);
        var (next, outcome) = RuleEvaluators.DeviceOffline(s, offline);
        await SaveAsync(RuleTarget.Device, device.Id, AlertType.DeviceOffline, next, ct);
        await ApplyAsync(outcome, new AlertSignal(device.FacilityId, AlertType.DeviceOffline, rule.Severity,
            null, null, device.Id, null, $"{device.Name} ({device.DeviceCode}) is offline",
            device.LastSeenAt ?? at, at,
            new Dictionary<string, object?> { ["device_code"] = device.DeviceCode, ["last_seen_at"] = device.LastSeenAt }),
            ct);
    }

    // ------------------------------------------------------------------ sweep (time-based rules, §6.3 step 4)
    /// <summary>
    /// Ends flow episodes whose readings stopped (node silent or quiet hours over) and fires
    /// PUMP_LONG_RUN for a pump still running past its limit even between readings.
    /// </summary>
    public async Task SweepAsync(MonitoringConfig cfg, DateTimeOffset now, DateTimeOffset staleBefore,
        CancellationToken ct)
    {
        var flowStates = await db.RuleStates
            .Where(s => s.TargetType == RuleTarget.Zone &&
                        (s.Rule == AlertType.ContinuousFlow || s.Rule == AlertType.AfterHoursFlow))
            .ToListAsync(ct);
        foreach (var row in flowStates)
        {
            if (cfg.Zone(row.TargetId) is not { } zone) continue;
            var rule = cfg.Rule(RuleTarget.Zone, zone.Id, row.Rule);
            var s = Deserialize(row.State, new FlowEpisodeState());
            if (s.FlowStartedAt is null) continue;

            var breakAfter = TimeSpan.FromMinutes(rule?.Params.BreakMinutes ?? RuleDefaults.BreakMinutes);
            var (next, outcome) = RuleEvaluators.EndIfBroken(s, now, breakAfter);
            if (row.Rule == AlertType.AfterHoursFlow && next.FlowStartedAt is not null)
            {
                var local = TimeOnly.FromDateTime(LocalTime.Local(now, cfg.TimeZone(zone.FacilityId)));
                if (!LocalTime.InQuietHours(local, zone.QuietHoursStart, zone.QuietHoursEnd))
                    (next, outcome) = (new FlowEpisodeState(), s.Fired ? RuleOutcome.Clear : RuleOutcome.None);
            }
            if (rule is null) (next, outcome) = (new FlowEpisodeState(), RuleOutcome.None);   // rule disabled
            if (next == s) continue;

            row.State = Serialize(next);
            if (outcome == RuleOutcome.Clear)
                await alerts.MarkClearedAsync(row.Rule, zone.Id, null, null, s.LastFlowAt ?? now, ct);
        }

        var openRuns = await db.PumpRuns.AsNoTracking().Where(p => p.StoppedAt == null).ToListAsync(ct);
        foreach (var run in openRuns)
        {
            if (cfg.EquipmentById(run.EquipmentId) is not { } pump) continue;
            var channel = await db.SensorChannels.AsNoTracking()
                .Where(c => c.EquipmentId == pump.Id && c.Type == ChannelType.PumpCurrent && c.DeletedAt == null)
                .Select(c => new { c.Id, c.LastReadingAt })
                .FirstOrDefaultAsync(ct);
            // A silent node says nothing about the pump: only judge runs we are still hearing about.
            if (channel?.LastReadingAt is not { } last || last < staleBefore) continue;
            await PumpLongRunAsync(cfg, pump, channel.Id, run.StartedAt, now, null, ct);
        }
    }

    // ------------------------------------------------------------------ helpers
    private async Task ApplyAsync(RuleOutcome outcome, AlertSignal signal, CancellationToken ct)
    {
        switch (outcome)
        {
            case RuleOutcome.Fire:
                await alerts.RaiseAsync(signal, ct);
                break;
            case RuleOutcome.Ongoing:
                await alerts.TouchAsync(signal, ct);
                break;
            case RuleOutcome.Clear:
                await alerts.MarkClearedAsync(signal.Type, signal.ZoneId, signal.EquipmentId, signal.DeviceId,
                    signal.SeenAt, ct);
                break;
        }
    }

    private async Task<T> LoadAsync<T>(RuleTarget target, Guid id, AlertType rule, T empty, CancellationToken ct)
    {
        var row = await db.RuleStates.FindAsync([target, id, rule], ct);
        return row is null ? empty : Deserialize(row.State, empty);
    }

    private async Task SaveAsync<T>(RuleTarget target, Guid id, AlertType rule, T state, CancellationToken ct)
    {
        var json = Serialize(state);
        var row = await db.RuleStates.FindAsync([target, id, rule], ct);
        if (row is null)
            db.RuleStates.Add(new RuleState { TargetType = target, TargetId = id, Rule = rule, State = json });
        else if (row.State != json)
            row.State = json;
    }

    private static T Deserialize<T>(string json, T empty)
    {
        try { return JsonSerializer.Deserialize<T>(json, RuleParams.DbJson) ?? empty; }
        catch (JsonException) { return empty; }
    }

    private static string Serialize<T>(T state) => JsonSerializer.Serialize(state, RuleParams.DbJson);

    // A flow episode is over when the water stopped (its last flowing reading), not when we noticed.
    private static DateTimeOffset SeenOrStopped(RuleOutcome outcome, FlowEpisodeState before, DateTimeOffset ts) =>
        outcome == RuleOutcome.Clear ? before.LastFlowAt ?? ts : ts;

    private static string Hhmm(TimeOnly? t) => t?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
}
