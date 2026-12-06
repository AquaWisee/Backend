using System.Text.Json;
using Aquawise.Api.Ai;
using Aquawise.Api.Data;
using Aquawise.Api.Endpoints;
using Aquawise.Api.Readings;

namespace Aquawise.Api.Tests;

public class AiSummaryTests
{
    private static readonly Guid Kitchen = Guid.NewGuid(), Laundry = Guid.NewGuid(), Pump = Guid.NewGuid();
    private static readonly DateOnly From = new(2026, 11, 1), To = new(2026, 11, 30);

    private static readonly Dictionary<Guid, string> Zones = new() { [Kitchen] = "Kitchen (KIT)", [Laundry] = "Laundry (LAU)" };
    private static readonly Dictionary<Guid, string> Equipment = new() { [Pump] = "Main pump (PMP-01)" };

    private static ZoneDay Day(Guid zone, DateOnly d, decimal liters, decimal? rate = 40m) => new(zone, d, liters, 6m, rate);

    private static AiDigest Digest(IReadOnlyList<AlertFact>? alerts = null, IReadOnlyList<WorkOrderFact>? workOrders = null,
        decimal? rate = 40m) =>
        AiDigestShape.Build("Rig (RIG)", From, To, Zones, Equipment,
            [Day(Laundry, From, 3000, rate), Day(Kitchen, From, 1000, rate)],
            [Day(Laundry, new DateOnly(2026, 10, 5), 2000, rate)],
            alerts ?? [], workOrders ?? [], returned: 1);

    [Fact]
    public void Previous_period_has_the_same_length_right_before()
    {
        var d = Digest();
        Assert.Equal((new DateOnly(2026, 10, 2), new DateOnly(2026, 10, 31)), (d.PreviousFrom, d.PreviousTo));
    }

    [Fact]
    public void Consumption_change_and_cost_per_zone()
    {
        var c = Digest().Consumption;
        Assert.Equal((4000m, 2000m, 100m), (c.Liters, c.PreviousLiters, c.ChangePct));
        Assert.Equal(160m, c.EstimatedCostPhp);                         // 4 m³ × 40
        Assert.Equal("Laundry (LAU)", c.Zones[0].Zone);                  // most water first
        Assert.Equal(50m, c.Zones[0].ChangePct);                         // 3000 vs 2000
        Assert.Null(c.Zones[1].ChangePct);                               // kitchen had no previous use
        Assert.Null(Digest(rate: null).Consumption.EstimatedCostPhp);    // rate not set, never 0
    }

    [Fact]
    public void US08_laundry_with_four_leak_alerts_is_a_repeated_leak_zone()
    {
        var d = Digest(alerts:
        [
            new(AlertType.ContinuousFlow, AlertSeverity.Medium, Laundry, null, 3, AlertStatus.Open),
            new(AlertType.AfterHoursFlow, AlertSeverity.High, Laundry, null, 1, AlertStatus.Resolved),
            new(AlertType.HighConsumption, AlertSeverity.Low, Kitchen, null, 5, AlertStatus.Open),   // not leak-type
        ]);
        Assert.Equal(["Laundry (LAU)"], d.Alerts.RepeatedLeakZones);
        Assert.Equal(4, d.Alerts.ByZone.Single(z => z.Zone == "Laundry (LAU)").LeakOccurrences);
        Assert.Equal((3, 9, 1, 2), (d.Alerts.Alerts, d.Alerts.Occurrences, d.Alerts.HighSeverity, d.Alerts.StillOpen));

        var text = TemplateProvider.Write(d);
        Assert.Contains(text.SuggestedInspectionAreas!, s => s.Contains("Laundry (LAU)"));
        Assert.Contains(text.SuspectedLeakZones!, s => s.Contains("Laundry (LAU)") && s.Contains("possible"));
    }

    [Fact]
    public void Equipment_with_two_issues_is_repeated()
    {
        var d = Digest(
            alerts: [new(AlertType.PumpLongRun, AlertSeverity.Medium, null, Pump, 1, AlertStatus.Resolved)],
            workOrders: [new(WorkOrderPriority.High, WorkOrderStatus.Assigned, Pump, true, false, false)]);
        Assert.Equal([new DigestCount("Main pump (PMP-01)", 2)], d.WorkOrders.RepeatedEquipment);
        Assert.Equal([new DigestCount("HIGH", 1)], d.WorkOrders.OpenByPriority);
    }

    [Fact]
    public void Digest_carries_no_personal_data()
    {
        var json = JsonSerializer.Serialize(Digest(), AiJson.Options);
        Assert.DoesNotContain("email", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("user", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("photo", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Template_fills_every_section_and_says_when_rate_is_missing()
    {
        var s = TemplateProvider.Write(Digest(rate: null));
        Assert.All(s.All, items => Assert.NotEmpty(items!));
        Assert.Contains(s.EstimatedCosts!, x => x.Contains("not set"));
        Assert.NotNull(s.Clean());
    }

    [Fact]
    public void Provider_answer_missing_a_section_is_rejected()
    {
        const string json = """
            {"operationsOverview":["ok"],"suspectedLeakZones":[],"consumptionTrends":[],"estimatedCosts":[],
             "maintenanceConcerns":[],"suggestedInspectionAreas":[]}
            """;
        Assert.Null(JsonSerializer.Deserialize<AiSections>(json, AiJson.Options)!.Clean());
    }

    [Theory]
    [InlineData("LAST_7_DAYS", null, "2026-11-24", "2026-11-30")]
    [InlineData("last_30_days", null, "2026-11-01", "2026-11-30")]
    [InlineData("MONTH", null, "2026-11-01", "2026-11-30")]
    [InlineData("MONTH", "2026-10", "2026-10-01", "2026-10-31")]
    public void Period_resolves_to_local_dates(string period, string? month, string from, string to)
    {
        var r = AiSummaryEndpoints.Resolve(new CreateAiSummaryRequest(null, period, month, null, null), To);
        Assert.Equal((DateOnly.Parse(from), DateOnly.Parse(to)), r.Value);
    }

    [Theory]
    [InlineData("WEEK", null)]
    [InlineData("MONTH", "2026-12")]   // future
    [InlineData("MONTH", "11/2026")]
    [InlineData("CUSTOM", null)]       // from/to missing
    public void Bad_periods_are_refused(string period, string? month) =>
        Assert.False(AiSummaryEndpoints.Resolve(new CreateAiSummaryRequest(null, period, month, null, null), To).Ok);

    [Theory]
    [InlineData("telemetry_interval_s", "5", "10", true)]
    [InlineData("telemetry_interval_s", "5", "61", false)]
    [InlineData("verification_window_min", "5", "\"30\"", false)]
    [InlineData("ingest_distance_cm", """{"min": 20, "max": 450}""", """{"min": 25, "max": 400}""", true)]
    [InlineData("ingest_distance_cm", """{"min": 20, "max": 450}""", """{"min": 400, "max": 25}""", false)]
    [InlineData("ingest_distance_cm", """{"min": 20, "max": 450}""", """{"low": 20, "max": 450}""", false)]
    public void Settings_keep_their_shape_and_range(string key, string current, string value, bool ok)
    {
        using var c = JsonDocument.Parse(current);
        using var v = JsonDocument.Parse(value);
        Assert.Equal(ok, SettingsEndpoints.Validate(key, c.RootElement, v.RootElement) is null);
    }
}
