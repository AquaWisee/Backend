using Aquawise.Api.Calibration;
using Aquawise.Api.Data;
using Aquawise.Api.Readings;
using Aquawise.Api.Reports;
using TestResult = Aquawise.Api.Data.TestResult;

namespace Aquawise.Api.Tests;

public class CalibrationAndReportTests
{
    [Fact]
    public void Trial_k_factor_is_pulses_per_liter() =>
        Assert.Equal(452.5m, CalibrationMath.KFactor(4525, 10m));

    [Fact]
    public void Average_and_spread_of_three_trials()
    {
        var s = CalibrationMath.Stats([450m, 460m, 455m])!;
        Assert.Equal(3, s.Count);
        Assert.Equal(455m, s.AverageK);
        Assert.Equal(2.2m, s.SpreadPct);   // (460 - 450) / 455
        Assert.Null(CalibrationMath.Stats([]));
    }

    [Fact]
    public void US18_flow_test_plus_three_percent_passes()
    {
        var r = CalibrationMath.Accuracy(ChannelType.Flow, 10.0m, 10.3m, passPct: 5, passCm: 2)!;
        Assert.Equal(("L", 3.00m, TestResult.Pass), (r.Unit, r.ErrorPct, r.Result));
        Assert.Equal(0.3m, r.ErrorAbs);
    }

    [Theory]
    [InlineData(10.0, 10.5, TestResult.Pass)]    // exactly 5 %
    [InlineData(10.0, 10.51, TestResult.Fail)]
    [InlineData(10.0, 9.4, TestResult.Fail)]     // -6 %
    public void Flow_pass_mark_is_absolute_percent(double actual, double sensor, TestResult expected) =>
        Assert.Equal(expected, CalibrationMath.Accuracy(ChannelType.Flow, (decimal)actual, (decimal)sensor, 5, 2)!.Result);

    [Theory]
    [InlineData(100.0, 102.0, TestResult.Pass)]  // +2 cm: O5 limit
    [InlineData(100.0, 97.9, TestResult.Fail)]
    public void Tank_pass_mark_is_centimeters(double actual, double sensor, TestResult expected)
    {
        var r = CalibrationMath.Accuracy(ChannelType.TankLevel, (decimal)actual, (decimal)sensor, 5, 2)!;
        Assert.Equal(("cm", expected), (r.Unit, r.Result));
    }

    [Fact]
    public void Pump_and_contact_sensors_have_no_accuracy_test() =>
        Assert.Null(CalibrationMath.Accuracy(ChannelType.PumpCurrent, 1, 1, 5, 2));

    [Fact]
    public void Cost_of_days_uses_each_days_rate_and_null_when_no_rate()
    {
        var zone = Guid.NewGuid();
        ZoneDay Day(int d, decimal liters, decimal? rate) => new(zone, new DateOnly(2026, 12, d), liters, 0, rate);

        Assert.Equal(2.5m * 40 + 1m * 50, ConsumptionQueries.SumCost([Day(1, 2500, 40), Day(2, 1000, 50)]));
        Assert.Equal(100m, ConsumptionQueries.SumCost([Day(1, 2500, 40), Day(2, 1000, null)]));   // US-06
        Assert.Null(ConsumptionQueries.SumCost([Day(1, 2500, null)]));
    }

    [Theory]
    [InlineData("Laundry", "Laundry")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("=HYPERLINK(\"x\")", "\"'=HYPERLINK(\"\"x\"\")\"")]   // no formulas in Excel
    [InlineData("-1.5", "-1.5")]                                       // negative numbers stay numbers
    [InlineData("@cmd", "'@cmd")]
    public void Csv_cells_are_quoted_and_never_formulas(string value, string expected) =>
        Assert.Equal(expected, ReportRenderer.Cell(value));

    [Fact]
    public void Pdf_renders()
    {
        var doc = new ReportDocument("Water Consumption Report", "Demo", new DateOnly(2026, 11, 1),
            new DateOnly(2026, 11, 30), "2026-12-05 10:00", "Grace", ["Note"],
            [new ReportTable("Per zone", ["Zone", "Liters"], [["Laundry", "12.5"]]), new ReportTable("Empty", ["A"], [])]);
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        var pdf = ReportRenderer.Pdf(doc);
        Assert.True(pdf.AsSpan().StartsWith("%PDF"u8));
    }
}
