using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace Aquawise.Api.Ai;

/// <summary>FR-10.2: the seven sections of a summary, each a few short sentences.</summary>
public sealed record AiSections(
    IReadOnlyList<string>? OperationsOverview,
    IReadOnlyList<string>? SuspectedLeakZones,
    IReadOnlyList<string>? ConsumptionTrends,
    IReadOnlyList<string>? EstimatedCosts,
    IReadOnlyList<string>? MaintenanceConcerns,
    IReadOnlyList<string>? SuggestedInspectionAreas,
    IReadOnlyList<string>? ManagementRecommendations)
{
    public static readonly string[] Names =
    [
        "operationsOverview", "suspectedLeakZones", "consumptionTrends", "estimatedCosts",
        "maintenanceConcerns", "suggestedInspectionAreas", "managementRecommendations",
    ];

    private const int MaxItems = 8, MaxChars = 600;

    /// <summary>Trimmed and capped; null when a section is missing (the provider's answer is unusable).</summary>
    public AiSections? Clean()
    {
        IReadOnlyList<string>? C(IReadOnlyList<string>? items) => items?
            .Select(s => (s ?? "").Trim()).Where(s => s.Length > 0)
            .Select(s => s.Length > MaxChars ? s[..MaxChars] : s).Take(MaxItems).ToList();

        var c = new AiSections(C(OperationsOverview), C(SuspectedLeakZones), C(ConsumptionTrends), C(EstimatedCosts),
            C(MaintenanceConcerns), C(SuggestedInspectionAreas), C(ManagementRecommendations));
        return c.All.Any(s => s is null) ? null : c;
    }

    public IEnumerable<IReadOnlyList<string>?> All =>
    [
        OperationsOverview, SuspectedLeakZones, ConsumptionTrends, EstimatedCosts,
        MaintenanceConcerns, SuggestedInspectionAreas, ManagementRecommendations,
    ];

    public static readonly string[] Headings =
    [
        "Operations overview", "Suspected leak zones", "Consumption trends", "Estimated costs",
        "Maintenance concerns", "Suggested areas for inspection", "Management recommendations",
    ];
}

public sealed record AiResult(AiSections Sections, int? TokensUsed);

/// <summary>FR-10.5: the provider is picked by configuration (Ai:Provider); callers only see this.</summary>
public interface IAiSummaryProvider
{
    string Name { get; }
    string Model { get; }
    Task<AiResult> SummarizeAsync(AiDigest digest, CancellationToken ct);
}

public sealed class AiProviderException(string message) : Exception(message);

public sealed class GeminiOptions
{
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "gemini-2.5-flash";
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/";
    public int TimeoutSeconds { get; set; } = 30;
}

public sealed class AiOptions
{
    /// <summary>gemini, or template (no AI: plain sentences built from the digest).</summary>
    public string Provider { get; set; } = "template";
    public GeminiOptions Gemini { get; set; } = new();
}

public static class AiSetup
{
    public const string SystemPrompt = """
        You write a short plain-language water operations summary for a facility manager.
        Use ONLY the figures in the JSON digest you are given. Do not invent, estimate or recompute numbers.
        Leaks are always "possible" or "suspected", never confirmed.
        Suggest; do not decide. Never say that a record, alert or work order was created, changed or closed.
        Zones and equipment appear as "Name (CODE)"; use those names. Volumes in L or m³, money in PHP.
        If a cost is null, say the water rate is not set. If a list is empty, say there is nothing to report.
        Write 1 to 5 short sentences per section, in English.
        """;

    /// <summary>Gemini when it is chosen and has a key; otherwise the template provider (works offline).</summary>
    public static string AddAiSummaries(this IServiceCollection services, IConfiguration config)
    {
        var o = config.GetSection("Ai").Get<AiOptions>() ?? new AiOptions();
        services.AddScoped<AiDigestBuilder>();
        if (o.Provider.Equals("gemini", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(o.Gemini.ApiKey))
        {
            services.AddSingleton(o.Gemini);
            services.AddHttpClient<IAiSummaryProvider, GeminiProvider>(http =>
            {
                http.BaseAddress = new Uri(o.Gemini.BaseUrl);
                http.Timeout = TimeSpan.FromSeconds(Math.Clamp(o.Gemini.TimeoutSeconds, 5, 120));
                http.DefaultRequestHeaders.Add("x-goog-api-key", o.Gemini.ApiKey);
            });
            return $"gemini ({o.Gemini.Model})";
        }
        services.AddSingleton<IAiSummaryProvider, TemplateProvider>();
        return o.Provider.Equals("template", StringComparison.OrdinalIgnoreCase)
            ? "template"
            : $"template ({o.Provider} has no API key)";
    }
}

/// <summary>Google Gemini generateContent with a JSON response schema for the seven sections.</summary>
public sealed class GeminiProvider(HttpClient http, GeminiOptions options) : IAiSummaryProvider
{
    public string Name => "gemini";
    public string Model => options.Model;

    private static readonly object Schema = new
    {
        type = "OBJECT",
        properties = AiSections.Names.ToDictionary(n => n, _ => (object)new { type = "ARRAY", items = new { type = "STRING" } }),
        required = AiSections.Names,
        propertyOrdering = AiSections.Names,
    };

    public async Task<AiResult> SummarizeAsync(AiDigest digest, CancellationToken ct)
    {
        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = AiSetup.SystemPrompt } } },
            contents = new[]
            {
                new { role = "user", parts = new[] { new { text = JsonSerializer.Serialize(digest, AiJson.Options) } } },
            },
            generationConfig = new { temperature = 0.2, responseMimeType = "application/json", responseSchema = Schema },
        };

        using var res = await http.PostAsJsonAsync($"v1beta/models/{options.Model}:generateContent", body, ct);
        if (!res.IsSuccessStatusCode)
            throw new AiProviderException($"Gemini returned {(int)res.StatusCode}.");

        var reply = await res.Content.ReadFromJsonAsync<GeminiReply>(AiJson.Options, ct);
        var text = reply?.Candidates?.FirstOrDefault()?.Content?.Parts?.FirstOrDefault()?.Text
                   ?? throw new AiProviderException("Gemini returned no text.");
        var sections = JsonSerializer.Deserialize<AiSections>(text, AiJson.Options)?.Clean()
                       ?? throw new AiProviderException("Gemini's answer is missing a section.");
        return new AiResult(sections, reply.UsageMetadata?.TotalTokenCount);
    }

    private sealed record GeminiReply(List<Candidate>? Candidates, Usage? UsageMetadata);
    private sealed record Candidate(ContentBody? Content);
    private sealed record ContentBody(List<Part>? Parts);
    private sealed record Part(string? Text);
    private sealed record Usage(int? TotalTokenCount);
}

/// <summary>No AI: the same sections written from the digest with fixed sentences. Offline demo fallback.</summary>
public sealed class TemplateProvider : IAiSummaryProvider
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public string Name => "template";
    public string Model => "rules-v1";

    public Task<AiResult> SummarizeAsync(AiDigest d, CancellationToken ct) => Task.FromResult(new AiResult(Write(d), null));

    public static AiSections Write(AiDigest d)
    {
        var c = d.Consumption;
        var a = d.Alerts;
        var w = d.WorkOrders;

        List<string> overview =
        [
            $"{d.Facility} used {L(c.Liters)} ({M3(c.Liters)}) from {d.From:yyyy-MM-dd} to {d.To:yyyy-MM-dd}{Vs(c.ChangePct)}.",
            $"{a.Alerts} alert(s) were active ({a.HighSeverity} high severity, {a.StillOpen} still open).",
            $"{w.Created} work order(s) were created and {w.Completed} completed; {w.Open} are open.",
        ];

        var leaks = a.ByZone.Where(z => z.LeakOccurrences > 0)
            .Select(z => $"{z.Zone}: {z.LeakOccurrences} possible leak occurrence(s) ({string.Join(", ", z.Types)}).")
            .ToList();
        if (leaks.Count == 0) leaks.Add("No possible leak alerts in this period.");

        var trends = c.Zones.Where(z => z.Liters > 0 || z.PreviousLiters > 0).Take(5)
            .Select(z => $"{z.Zone}: {L(z.Liters)}{Vs(z.ChangePct)}, peak flow {N(z.PeakFlowLpm)} L/min.").ToList();
        if (trends.Count == 0) trends.Add("No consumption was recorded in this period.");

        List<string> costs = c.EstimatedCostPhp is { } cost
            ?
            [
                $"Estimated cost: PHP {cost.ToString("N2", Inv)}" +
                (c.PreviousCostPhp is { } p ? $" (previous period PHP {p.ToString("N2", Inv)})." : "."),
                "Estimates may differ from the utility bill.",
            ]
            : ["The water rate is not set, so there is no cost estimate."];

        var concerns = new List<string>();
        if (w.Open > 0)
            concerns.Add($"{w.Open} open work order(s): " +
                         string.Join(", ", w.OpenByPriority.Select(p => $"{p.Count} {p.Name}")) + ".");
        if (w.Returned > 0) concerns.Add($"{w.Returned} work order(s) were returned to a technician.");
        concerns.AddRange(w.RepeatedEquipment.Select(e => $"{e.Name} had {e.Count} issues."));
        if (concerns.Count == 0) concerns.Add("No open maintenance concerns.");

        var inspect = a.RepeatedLeakZones.Select(z => $"{z}: repeated possible leak alerts.")
            .Concat(w.RepeatedEquipment.Select(e => $"{e.Name}: repeated issues.")).ToList();
        if (inspect.Count == 0) inspect.Add("No repeated problems; keep routine checks.");

        var advice = new List<string>();
        if (c.EstimatedCostPhp is null) advice.Add("Enter the water rate so costs can be estimated.");
        advice.AddRange(a.RepeatedLeakZones.Select(z =>
            $"Send a technician to inspect {z}, and check that its quiet hours and limits fit normal use."));
        if (w.Returned > 0) advice.Add("Review returned work orders with the technicians.");
        if (c.ChangePct is > 20) advice.Add("Consumption rose by more than 20%; compare zone use with the previous period.");
        if (advice.Count == 0) advice.Add("No action needed beyond routine monitoring.");

        return new AiSections(overview, leaks, trends, costs, concerns, inspect, advice);
    }

    private static string N(decimal v) => v.ToString("0.#", Inv);
    private static string L(decimal liters) => $"{liters.ToString("N1", Inv)} L";
    private static string M3(decimal liters) => $"{(liters / 1000m).ToString("0.###", Inv)} m³";
    private static string Vs(decimal? pct) => pct is { } p
        ? $", {(p >= 0 ? "up" : "down")} {Math.Abs(p).ToString("0.#", Inv)}% from the previous period"
        : "";
}
