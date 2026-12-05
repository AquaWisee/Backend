namespace Aquawise.Api.Monitoring.Rules;

/// <summary>What a rule evaluation means for the alert.</summary>
public enum RuleOutcome
{
    /// <summary>Nothing to do.</summary>
    None,
    /// <summary>A new episode crossed the threshold: raise the alert, or count one more occurrence.</summary>
    Fire,
    /// <summary>The episode that already fired is still going: refresh last_seen_at.</summary>
    Ongoing,
    /// <summary>The condition ended. The alert stays until a person closes it.</summary>
    Clear,
}

// Rule state kept in rule_states.state (PRD §6.3). Stored as snake_case JSON.
public sealed record FlowEpisodeState(DateTimeOffset? FlowStartedAt = null, DateTimeOffset? LastFlowAt = null,
    bool Fired = false);
public sealed record WetState(int WetCount = 0, bool Fired = false);
public sealed record LevelState(bool Below = false);
public sealed record DailyState(DateOnly? FiredDate = null);
public sealed record PumpRunState(DateTimeOffset? RunStartedAt = null, bool Fired = false);
public sealed record CyclingState(List<DateTimeOffset>? Starts = null, bool Fired = false);
public sealed record OfflineState(bool Fired = false);

/// <summary>
/// The rules (F3, F4) as pure functions: (state, input, params) → (new state, outcome).
/// No I/O, so every threshold and edge case is unit-tested. Readings carry the device
/// timestamp as their clock, so buffered readings replay in order.
/// </summary>
public static class RuleEvaluators
{
    /// <summary>
    /// CONTINUOUS_FLOW (FR-3.1): flow at or above the minimum for <paramref name="minDuration"/>
    /// with no break of <paramref name="breakAfter"/> or longer. A break ends the episode;
    /// the next flow starts a new one.
    /// </summary>
    public static (FlowEpisodeState, RuleOutcome) SustainedFlow(FlowEpisodeState s, DateTimeOffset ts, bool flowing,
        TimeSpan minDuration, TimeSpan breakAfter)
    {
        if (s.LastFlowAt is { } latest && ts < latest) return (s, RuleOutcome.None);   // older than what we've seen

        if (flowing)
        {
            var newEpisode = s.FlowStartedAt is null || s.LastFlowAt is not { } last || ts - last >= breakAfter;
            var next = newEpisode ? new FlowEpisodeState(ts, ts, false) : s with { LastFlowAt = ts };
            if (ts - next.FlowStartedAt!.Value < minDuration) return (next, RuleOutcome.None);
            return next.Fired ? (next, RuleOutcome.Ongoing) : (next with { Fired = true }, RuleOutcome.Fire);
        }

        return EndIfBroken(s, ts, breakAfter);
    }

    /// <summary>Sweep tick for flow rules: closes an episode whose readings stopped showing flow.</summary>
    public static (FlowEpisodeState, RuleOutcome) EndIfBroken(FlowEpisodeState s, DateTimeOffset now, TimeSpan breakAfter)
    {
        if (s.FlowStartedAt is null || s.LastFlowAt is not { } last || now - last < breakAfter)
            return (s, RuleOutcome.None);
        return (new FlowEpisodeState(), s.Fired ? RuleOutcome.Clear : RuleOutcome.None);
    }

    /// <summary>
    /// AFTER_HOURS_FLOW (FR-3.2): sustained flow inside the zone's quiet hours. Leaving quiet
    /// hours ends the episode at once.
    /// </summary>
    public static (FlowEpisodeState, RuleOutcome) AfterHoursFlow(FlowEpisodeState s, DateTimeOffset ts, bool flowing,
        bool inQuietHours, TimeSpan minDuration, TimeSpan breakAfter)
    {
        if (!inQuietHours)
            return s.FlowStartedAt is null
                ? (s, RuleOutcome.None)
                : (new FlowEpisodeState(), s.Fired ? RuleOutcome.Clear : RuleOutcome.None);
        return SustainedFlow(s, ts, flowing, minDuration, breakAfter);
    }

    /// <summary>HIGH_CONSUMPTION (FR-3.3): today's liters above the zone's daily limit; fires once per local day.</summary>
    public static (DailyState, RuleOutcome) HighConsumption(DailyState s, DateOnly today, decimal litersToday,
        decimal? dailyLimit)
    {
        if (dailyLimit is not > 0 || litersToday <= dailyLimit) return (s, RuleOutcome.None);
        return s.FiredDate == today ? (s, RuleOutcome.Ongoing) : (new DailyState(today), RuleOutcome.Fire);
    }

    /// <summary>WATER_DETECTED (FR-3.4): <paramref name="needed"/> wet readings in a row (debounce).</summary>
    public static (WetState, RuleOutcome) WaterDetected(WetState s, bool wet, int needed)
    {
        needed = Math.Max(1, needed);
        if (!wet) return (new WetState(), s.Fired ? RuleOutcome.Clear : RuleOutcome.None);
        var count = Math.Min(s.WetCount + 1, needed);
        if (count < needed) return (new WetState(count), RuleOutcome.None);
        return s.Fired ? (new WetState(count, true), RuleOutcome.Ongoing) : (new WetState(count, true), RuleOutcome.Fire);
    }

    /// <summary>
    /// LOW_TANK / CRITICAL_TANK (FR-4.3): level at or below the threshold. Clears only once
    /// the level is <paramref name="hysteresis"/> points above it, so a level hovering at the
    /// line doesn't raise a new episode every reading.
    /// </summary>
    public static (LevelState, RuleOutcome) TankLevel(LevelState s, decimal levelPct, decimal thresholdPct,
        decimal hysteresis = RuleDefaults.TankHysteresisPct)
    {
        if (levelPct <= thresholdPct)
            return s.Below ? (s, RuleOutcome.Ongoing) : (new LevelState(true), RuleOutcome.Fire);
        if (s.Below && levelPct > thresholdPct + hysteresis) return (new LevelState(), RuleOutcome.Clear);
        return (s, RuleOutcome.None);
    }

    /// <summary>PUMP_LONG_RUN (FR-4.5): the open run has lasted <paramref name="maxRun"/> or longer.</summary>
    public static (PumpRunState, RuleOutcome) PumpLongRun(PumpRunState s, DateTimeOffset? runStartedAt,
        DateTimeOffset now, TimeSpan maxRun)
    {
        if (runStartedAt is null) return (new PumpRunState(), s.Fired ? RuleOutcome.Clear : RuleOutcome.None);
        var sameRun = s.RunStartedAt == runStartedAt;
        var next = new PumpRunState(runStartedAt, sameRun && s.Fired);
        if (now - runStartedAt.Value < maxRun) return (next, RuleOutcome.None);
        return next.Fired ? (next, RuleOutcome.Ongoing) : (next with { Fired = true }, RuleOutcome.Fire);
    }

    /// <summary>PUMP_SHORT_CYCLING (FR-4.6): more than <paramref name="maxStarts"/> starts within the window.</summary>
    public static (CyclingState, RuleOutcome) PumpShortCycling(CyclingState s, DateTimeOffset? newStart,
        DateTimeOffset now, int maxStarts, TimeSpan window)
    {
        var starts = (s.Starts ?? []).Where(t => now - t < window).ToList();
        if (newStart is { } st && !starts.Contains(st)) starts.Add(st);
        starts.Sort();
        if (starts.Count > maxStarts)
            return (new CyclingState(starts, true), s.Fired ? RuleOutcome.Ongoing : RuleOutcome.Fire);
        return (new CyclingState(starts), s.Fired ? RuleOutcome.Clear : RuleOutcome.None);
    }

    /// <summary>DEVICE_OFFLINE (FR-1.12): fires when the device goes OFFLINE, clears when it is back.</summary>
    public static (OfflineState, RuleOutcome) DeviceOffline(OfflineState s, bool offline) =>
        offline
            ? (new OfflineState(true), s.Fired ? RuleOutcome.Ongoing : RuleOutcome.Fire)
            : (new OfflineState(), s.Fired ? RuleOutcome.Clear : RuleOutcome.None);

    /// <summary>NORMAL / LOW / CRITICAL for the tank gauge (FR-4.2).</summary>
    public static Data.TankState TankStateOf(decimal levelPct, decimal lowPct, decimal criticalPct) =>
        levelPct <= criticalPct ? Data.TankState.Critical
        : levelPct <= lowPct ? Data.TankState.Low
        : Data.TankState.Normal;
}
