using Aquawise.Api.Data;

namespace Aquawise.Api.Calibration;

public sealed record TrialStats(int Count, decimal AverageK, decimal MinK, decimal MaxK, decimal SpreadPct);

public sealed record AccuracyOutcome(string Unit, decimal ErrorAbs, decimal ErrorPct, TestResult Result);

/// <summary>F8 arithmetic, kept free of I/O so it is unit-tested.</summary>
public static class CalibrationMath
{
    /// <summary>FR-8.2: a trial's K-factor = pulses ÷ reference liters (pulses per liter).</summary>
    public static decimal KFactor(int pulses, decimal referenceLiters) =>
        Math.Round(pulses / referenceLiters, 3, MidpointRounding.AwayFromZero);

    /// <summary>FR-8.2 average of the trials and their spread ((max − min) ÷ average), or null for none.</summary>
    public static TrialStats? Stats(IReadOnlyCollection<decimal> ks)
    {
        if (ks.Count == 0) return null;
        var avg = Math.Round(ks.Average(), 3, MidpointRounding.AwayFromZero);
        var min = ks.Min();
        var max = ks.Max();
        return new TrialStats(ks.Count, avg, min, max, Math.Round((max - min) / avg * 100, 2, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// FR-8.5/8.6: flow tests pass on |error %| ≤ accuracy_pass_pct (O4, liters);
    /// tank tests on |error| ≤ tank_accuracy_pass_cm (O5, cm). Same rounding as the
    /// generated columns in accuracy_tests (REVIEW R21).
    /// </summary>
    public static AccuracyOutcome? Accuracy(ChannelType type, decimal actual, decimal sensor, decimal passPct, decimal passCm)
    {
        var errorAbs = sensor - actual;
        var errorPct = Math.Round(errorAbs / actual * 100, 2, MidpointRounding.AwayFromZero);
        return type switch
        {
            ChannelType.Flow => new("L", errorAbs, errorPct, Math.Abs(errorPct) <= passPct ? TestResult.Pass : TestResult.Fail),
            ChannelType.TankLevel => new("cm", errorAbs, errorPct, Math.Abs(errorAbs) <= passCm ? TestResult.Pass : TestResult.Fail),
            _ => null,
        };
    }
}
