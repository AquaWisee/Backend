using Aquawise.Api.Data;
using Aquawise.Api.Monitoring.Rules;

namespace Aquawise.Api.Tests;

public class RuleEvaluatorsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 6, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan TwoMin = TimeSpan.FromMinutes(2);
    private static DateTimeOffset At(int seconds) => T0.AddSeconds(seconds);

    /// <summary>Feeds readings every 5 s; returns the outcomes.</summary>
    private static (FlowEpisodeState, List<RuleOutcome>) Flow(FlowEpisodeState s, int fromS, int toS, bool flowing)
    {
        var outcomes = new List<RuleOutcome>();
        for (var t = fromS; t <= toS; t += 5)
        {
            (s, var o) = RuleEvaluators.SustainedFlow(s, At(t), flowing, TwoMin, TwoMin);
            outcomes.Add(o);
        }
        return (s, outcomes);
    }

    // ------------------------------------------------------------------ CONTINUOUS_FLOW
    [Fact]
    public void Continuous_flow_fires_once_after_the_duration_then_stays_ongoing()
    {
        var (s, outcomes) = Flow(new FlowEpisodeState(), 0, 180, flowing: true);
        Assert.Equal(RuleOutcome.Fire, outcomes[24]);                       // t = 120 s
        Assert.All(outcomes.Take(24), o => Assert.Equal(RuleOutcome.None, o));
        Assert.All(outcomes.Skip(25), o => Assert.Equal(RuleOutcome.Ongoing, o));
        Assert.Single(outcomes, RuleOutcome.Fire);
        Assert.Equal(At(0), s.FlowStartedAt);
    }

    [Fact]
    public void Continuous_flow_survives_a_break_shorter_than_break_minutes()
    {
        var (s, _) = Flow(new FlowEpisodeState(), 0, 60, flowing: true);
        (s, _) = Flow(s, 65, 120, flowing: false);                          // 60 s pause < 2 min
        var (end, outcomes) = Flow(s, 125, 130, flowing: true);
        Assert.Equal(At(0), end.FlowStartedAt);                              // same episode
        Assert.Equal(RuleOutcome.Fire, outcomes[0]);                         // 125 s since start
    }

    [Fact]
    public void A_break_of_break_minutes_ends_the_episode_and_clears_a_fired_alert()
    {
        var (s, _) = Flow(new FlowEpisodeState(), 0, 150, flowing: true);    // fired at 120 s
        Assert.True(s.Fired);
        var (after, outcomes) = Flow(s, 155, 300, flowing: false);          // 150 s pause ≥ 2 min
        Assert.Contains(RuleOutcome.Clear, outcomes);
        Assert.Null(after.FlowStartedAt);

        var (next, again) = Flow(after, 305, 430, flowing: true);           // new episode
        Assert.Equal(At(305), next.FlowStartedAt);
        Assert.Single(again, RuleOutcome.Fire);
    }

    [Fact]
    public void A_gap_in_readings_longer_than_the_break_starts_a_new_episode()
    {
        var (s, _) = Flow(new FlowEpisodeState(), 0, 60, flowing: true);
        var (next, o) = RuleEvaluators.SustainedFlow(s, At(300), true, TwoMin, TwoMin);
        Assert.Equal(At(300), next.FlowStartedAt);
        Assert.Equal(RuleOutcome.None, o);
    }

    [Fact]
    public void An_older_replayed_reading_changes_nothing()
    {
        var (s, _) = Flow(new FlowEpisodeState(), 0, 60, flowing: true);
        var (next, o) = RuleEvaluators.SustainedFlow(s, At(30), false, TwoMin, TwoMin);
        Assert.Equal(s, next);
        Assert.Equal(RuleOutcome.None, o);
    }

    [Fact]
    public void Sweep_ends_an_episode_whose_readings_stopped()
    {
        var (s, _) = Flow(new FlowEpisodeState(), 0, 150, flowing: true);
        Assert.Equal(RuleOutcome.None, RuleEvaluators.EndIfBroken(s, At(200), TwoMin).Item2);
        var (end, o) = RuleEvaluators.EndIfBroken(s, At(270), TwoMin);
        Assert.Equal(RuleOutcome.Clear, o);
        Assert.Null(end.FlowStartedAt);
    }

    // ------------------------------------------------------------------ AFTER_HOURS_FLOW
    [Fact]
    public void After_hours_flow_counts_only_inside_quiet_hours()
    {
        var s = new FlowEpisodeState();
        RuleOutcome o;
        for (var t = 0; t <= 60; t += 5)
            (s, o) = RuleEvaluators.AfterHoursFlow(s, At(t), true, inQuietHours: false, TimeSpan.FromMinutes(1), TwoMin);
        Assert.Null(s.FlowStartedAt);

        for (var t = 65; t < 125; t += 5)
            (s, _) = RuleEvaluators.AfterHoursFlow(s, At(t), true, inQuietHours: true, TimeSpan.FromMinutes(1), TwoMin);
        (s, o) = RuleEvaluators.AfterHoursFlow(s, At(125), true, inQuietHours: true, TimeSpan.FromMinutes(1), TwoMin);
        Assert.Equal(RuleOutcome.Fire, o);

        (s, o) = RuleEvaluators.AfterHoursFlow(s, At(130), true, inQuietHours: false, TimeSpan.FromMinutes(1), TwoMin);
        Assert.Equal(RuleOutcome.Clear, o);
        Assert.Null(s.FlowStartedAt);
    }

    // ------------------------------------------------------------------ HIGH_CONSUMPTION
    [Fact]
    public void High_consumption_fires_once_per_local_day()
    {
        var day = new DateOnly(2026, 12, 2);
        var (s, o) = RuleEvaluators.HighConsumption(new DailyState(), day, 90m, 100m);
        Assert.Equal(RuleOutcome.None, o);
        (s, o) = RuleEvaluators.HighConsumption(s, day, 100.5m, 100m);
        Assert.Equal(RuleOutcome.Fire, o);
        (s, o) = RuleEvaluators.HighConsumption(s, day, 120m, 100m);
        Assert.Equal(RuleOutcome.Ongoing, o);
        (_, o) = RuleEvaluators.HighConsumption(s, day.AddDays(1), 101m, 100m);
        Assert.Equal(RuleOutcome.Fire, o);
    }

    [Fact]
    public void High_consumption_without_a_limit_never_fires() =>
        Assert.Equal(RuleOutcome.None,
            RuleEvaluators.HighConsumption(new DailyState(), new DateOnly(2026, 12, 2), 1e6m, null).Item2);

    // ------------------------------------------------------------------ WATER_DETECTED
    [Fact]
    public void Water_detected_needs_consecutive_wet_readings()
    {
        var s = new WetState();
        (s, var o) = RuleEvaluators.WaterDetected(s, true, 2);
        Assert.Equal(RuleOutcome.None, o);                     // one wet reading: debounce
        (s, o) = RuleEvaluators.WaterDetected(s, false, 2);
        Assert.Equal(RuleOutcome.None, o);
        (s, o) = RuleEvaluators.WaterDetected(s, true, 2);
        (s, o) = RuleEvaluators.WaterDetected(s, true, 2);
        Assert.Equal(RuleOutcome.Fire, o);
        (s, o) = RuleEvaluators.WaterDetected(s, true, 2);
        Assert.Equal(RuleOutcome.Ongoing, o);
        (_, o) = RuleEvaluators.WaterDetected(s, false, 2);
        Assert.Equal(RuleOutcome.Clear, o);
    }

    // ------------------------------------------------------------------ LOW_TANK / CRITICAL_TANK
    [Fact]
    public void Tank_level_uses_hysteresis_before_clearing()
    {
        var (s, o) = RuleEvaluators.TankLevel(new LevelState(), 30m, 30m);
        Assert.Equal(RuleOutcome.Fire, o);                     // at the threshold counts
        (s, o) = RuleEvaluators.TankLevel(s, 31m, 30m);
        Assert.Equal(RuleOutcome.None, o);                     // inside the 2-point band: still low
        (s, o) = RuleEvaluators.TankLevel(s, 29m, 30m);
        Assert.Equal(RuleOutcome.Ongoing, o);                  // not a new episode
        (s, o) = RuleEvaluators.TankLevel(s, 32.5m, 30m);
        Assert.Equal(RuleOutcome.Clear, o);
        Assert.False(s.Below);
    }

    [Theory]
    [InlineData(50, TankState.Normal)]
    [InlineData(30, TankState.Low)]
    [InlineData(15, TankState.Critical)]
    [InlineData(0, TankState.Critical)]
    public void Tank_state_follows_the_thresholds(decimal level, TankState expected) =>
        Assert.Equal(expected, RuleEvaluators.TankStateOf(level, 30m, 15m));

    // ------------------------------------------------------------------ pump
    [Fact]
    public void Pump_long_run_fires_once_per_run()
    {
        var max = TimeSpan.FromMinutes(3);
        var (s, o) = RuleEvaluators.PumpLongRun(new PumpRunState(), At(0), At(170), max);
        Assert.Equal(RuleOutcome.None, o);
        (s, o) = RuleEvaluators.PumpLongRun(s, At(0), At(180), max);
        Assert.Equal(RuleOutcome.Fire, o);
        (s, o) = RuleEvaluators.PumpLongRun(s, At(0), At(240), max);
        Assert.Equal(RuleOutcome.Ongoing, o);
        (s, o) = RuleEvaluators.PumpLongRun(s, null, At(250), max);
        Assert.Equal(RuleOutcome.Clear, o);
        (_, o) = RuleEvaluators.PumpLongRun(s, At(300), At(500), max);
        Assert.Equal(RuleOutcome.Fire, o);                     // a new run fires again
    }

    [Fact]
    public void Short_cycling_counts_starts_inside_the_window()
    {
        var window = TimeSpan.FromMinutes(60);
        var s = new CyclingState();
        RuleOutcome o = RuleOutcome.None;
        for (var i = 0; i < 6; i++)
        {
            (s, o) = RuleEvaluators.PumpShortCycling(s, At(i * 300), At(i * 300), 6, window);
            Assert.Equal(RuleOutcome.None, o);
        }
        (s, o) = RuleEvaluators.PumpShortCycling(s, At(1800), At(1800), 6, window);
        Assert.Equal(RuleOutcome.Fire, o);                     // 7th start within the hour
        Assert.Equal(7, s.Starts!.Count);

        (s, o) = RuleEvaluators.PumpShortCycling(s, null, At(3600 + 1000), 6, window);
        Assert.Equal(RuleOutcome.Clear, o);                    // old starts left the window
    }

    // ------------------------------------------------------------------ DEVICE_OFFLINE
    [Fact]
    public void Device_offline_fires_and_clears()
    {
        var (s, o) = RuleEvaluators.DeviceOffline(new OfflineState(), true);
        Assert.Equal(RuleOutcome.Fire, o);
        (s, o) = RuleEvaluators.DeviceOffline(s, true);
        Assert.Equal(RuleOutcome.Ongoing, o);
        (_, o) = RuleEvaluators.DeviceOffline(s, false);
        Assert.Equal(RuleOutcome.Clear, o);
    }

    // ------------------------------------------------------------------ params
    [Fact]
    public void Params_round_trip_with_snake_case_keys()
    {
        var p = RuleParams.FromDb("""{"minutes": 2, "break_minutes": 2, "min_flow_lpm": 1.0}""");
        Assert.Equal(2, p.Minutes);
        Assert.Equal(2, p.BreakMinutes);
        Assert.Equal(1.0m, p.MinFlowLpm);
        Assert.Equal("""{"minutes":2,"break_minutes":2,"min_flow_lpm":1.0}""", p.ToDb());
    }

    [Fact]
    public void Params_validator_reports_fields_in_camel_case()
    {
        var errors = RuleDefaults.Validate(AlertType.ContinuousFlow, new RuleParams { BreakMinutes = 0 }).ToList();
        Assert.Contains(errors, e => e.Field == "minutes");
        Assert.Contains(errors, e => e.Field == "breakMinutes");
        Assert.Empty(RuleDefaults.Validate(AlertType.LowTank, new RuleParams { LevelPct = 30 }));
    }

    [Theory]
    [InlineData(AlertType.LowTank, RuleTarget.Equipment, EquipmentType.Tank, true)]
    [InlineData(AlertType.LowTank, RuleTarget.Equipment, EquipmentType.Pump, false)]
    [InlineData(AlertType.PumpLongRun, RuleTarget.Equipment, EquipmentType.Pump, true)]
    [InlineData(AlertType.ContinuousFlow, RuleTarget.Zone, null, true)]
    [InlineData(AlertType.ContinuousFlow, RuleTarget.Equipment, EquipmentType.PipeSection, false)]
    [InlineData(AlertType.WaterDetected, RuleTarget.Equipment, EquipmentType.Tank, true)]
    public void Rules_apply_only_to_matching_targets(AlertType rule, RuleTarget target, EquipmentType? type, bool ok) =>
        Assert.Equal(ok, RuleDefaults.AppliesTo(rule, target, type));
}
