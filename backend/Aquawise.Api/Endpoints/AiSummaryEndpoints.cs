using System.Globalization;
using System.Text.Json;
using Aquawise.Api.Ai;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Reports;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

/// <summary>period: LAST_7_DAYS, LAST_30_DAYS, MONTH (month = "YYYY-MM", default this month) or CUSTOM (from, to).</summary>
public sealed record CreateAiSummaryRequest(Guid? FacilityId, string? Period, string? Month, DateOnly? From, DateOnly? To);

public sealed record AiSummaryListItem(Guid Id, Guid FacilityId, DateOnly PeriodFrom, DateOnly PeriodTo, string Provider,
    string Model, UserRef RequestedBy, DateTimeOffset CreatedAt);

public sealed record AiSummaryDto(Guid Id, Guid FacilityId, DateOnly PeriodFrom, DateOnly PeriodTo, string Provider,
    string Model, UserRef RequestedBy, DateTimeOffset CreatedAt, int? TokensUsed, string Notice, AiSections Sections,
    JsonElement Digest);

/// <summary>
/// F10 AI-assisted summary, Facility Manager only. The backend sends an aggregated digest
/// (no personal data) to the configured provider and stores digest and answer together.
/// It never creates, changes or closes any other record (FR-10.4).
/// </summary>
public static class AiSummaryEndpoints
{
    public const string Notice = "AI-generated summary. Figures come from the stored digest; verify before acting.";
    private const int MaxDays = 366;
    private static readonly string[] Periods = ["LAST_7_DAYS", "LAST_30_DAYS", "MONTH", "CUSTOM"];

    public static void MapAiSummaryEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/ai-summaries").WithTags("AI summaries").RequireAuthorization(Policies.FacilityManager);

        g.MapPost("/", async (CreateAiSummaryRequest req, AquawiseDbContext db, ICurrentUser cu, AiDigestBuilder digests,
            IAiSummaryProvider provider, SettingsService settings, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (req.FacilityId is null) return ApiError.Validation("facilityId", "Required.").ToResult();
            var visible = db.VisibleFacilityIds(cu);
            var facility = await db.Facilities.AsNoTracking()
                .SingleOrDefaultAsync(f => f.Id == req.FacilityId && f.DeletedAt == null && visible.Contains(f.Id), ct);
            if (facility is null) return ApiError.NotFound("Facility").ToResult();

            var tz = LocalTime.Zone(facility.TimeZone);
            var today = LocalTime.Date(DateTimeOffset.UtcNow, tz);
            var range = Resolve(req, today);
            if (!range.Ok) return range.Error!.ToResult();
            var (from, to) = range.Value;

            // FR-10.7: per facility per local day
            var limit = (int)SettingsService.Number(await settings.AllAsync(ct), "ai_summary_daily_limit", 20);
            var since = LocalTime.StartOfDay(today, tz);
            if (await db.AiSummaries.CountAsync(s => s.FacilityId == facility.Id && s.CreatedAt >= since, ct) >= limit)
                return new ApiError(StatusCodes.Status429TooManyRequests, "AI_DAILY_LIMIT",
                    $"This facility has used its {limit} summaries for today. Try again tomorrow.").ToResult();

            var digest = await digests.BuildAsync(facility, from, to, ct);
            AiResult result;
            try
            {
                result = await provider.SummarizeAsync(digest, ct);
            }
            catch (Exception ex) when (ex is AiProviderException or HttpRequestException or JsonException
                                           or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logs.CreateLogger("AiSummary").LogWarning("AI provider {Provider} failed: {Message}", provider.Name, ex.Message);
                return new ApiError(StatusCodes.Status503ServiceUnavailable, "AI_UNAVAILABLE",
                    "The AI service did not answer. Try again in a minute.").ToResult();
            }

            var row = new AiSummary
            {
                Id = Guid.CreateVersion7(), FacilityId = facility.Id, PeriodFrom = from, PeriodTo = to,
                Provider = provider.Name, Model = provider.Model, RequestedBy = cu.UserId!.Value,
                Digest = JsonSerializer.Serialize(digest, AiJson.Options),
                Summary = JsonSerializer.Serialize(result.Sections, AiJson.Options),
                TokensUsed = result.TokensUsed,
            };
            db.AiSummaries.Add(row);
            await db.SaveChangesAsync(ct);

            var dto = await DetailAsync(db, cu, row.Id, ct);
            return Results.Created($"/api/ai-summaries/{row.Id}", dto);
        }).RequireRateLimiting(RateLimits.Heavy)
          .WithSummary("Request an AI-assisted summary for a facility and period");

        g.MapGet("/", async ([AsParameters] ListQuery q, Guid? facilityId, AquawiseDbContext db, ICurrentUser cu,
            CancellationToken ct) =>
        {
            var query = Visible(db, cu);
            if (facilityId is not null) query = query.Where(s => s.FacilityId == facilityId);
            var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(s => s.CreatedAt)
                .Skip((q.SafePage - 1) * q.SafePageSize).Take(q.SafePageSize)
                .Include(s => s.RequestedByUser).ToListAsync(ct);
            var items = rows.Select(s => new AiSummaryListItem(s.Id, s.FacilityId, s.PeriodFrom, s.PeriodTo, s.Provider,
                s.Model, new UserRef(s.RequestedByUser.Id, s.RequestedByUser.FullName), s.CreatedAt)).ToList();
            return Results.Ok(new Paged<AiSummaryListItem>(items, q.SafePage, q.SafePageSize, total));
        }).WithSummary("Past summaries, newest first (FR-10.6)");

        g.MapGet("/{id:guid}", async (Guid id, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
            await DetailAsync(db, cu, id, ct) is { } dto ? Results.Ok(dto) : ApiError.NotFound("AI summary").ToResult())
         .WithSummary("One summary with its sections and the digest it was written from");

        g.MapGet("/{id:guid}/pdf", async (Guid id, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            if (await DetailAsync(db, cu, id, ct) is not { } s) return ApiError.NotFound("AI summary").ToResult();
            var facility = await db.Facilities.AsNoTracking().SingleAsync(f => f.Id == s.FacilityId, ct);
            var generated = LocalTime.Local(s.CreatedAt, LocalTime.Zone(facility.TimeZone))
                .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var tables = s.Sections.All.Zip(AiSections.Headings, (items, heading) =>
                new ReportTable(heading, ["Point"], (items ?? []).Select(i => (IReadOnlyList<string>)[i]).ToList())).ToList();
            var doc = new ReportDocument("AI-Assisted Summary", facility.Name, s.PeriodFrom, s.PeriodTo, generated,
                s.RequestedBy.FullName, [Notice, $"Provider: {s.Provider} ({s.Model})"], tables);
            return Results.File(ReportRenderer.Pdf(doc), "application/pdf",
                $"ai-summary_{s.PeriodFrom:yyyy-MM-dd}_{s.PeriodTo:yyyy-MM-dd}.pdf");
        }).WithSummary("Download a summary as PDF");
    }

    private static IQueryable<AiSummary> Visible(AquawiseDbContext db, ICurrentUser cu)
    {
        var visible = db.VisibleFacilityIds(cu);
        return db.AiSummaries.AsNoTracking().Where(s => visible.Contains(s.FacilityId));
    }

    private static async Task<AiSummaryDto?> DetailAsync(AquawiseDbContext db, ICurrentUser cu, Guid id, CancellationToken ct)
    {
        var s = await Visible(db, cu).Include(x => x.RequestedByUser).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (s is null) return null;
        return new AiSummaryDto(s.Id, s.FacilityId, s.PeriodFrom, s.PeriodTo, s.Provider, s.Model,
            new UserRef(s.RequestedByUser.Id, s.RequestedByUser.FullName), s.CreatedAt, s.TokensUsed, Notice,
            JsonSerializer.Deserialize<AiSections>(s.Summary, AiJson.Options)!,
            JsonDocument.Parse(s.Digest).RootElement.Clone());
    }

    /// <summary>The period as local dates, up to today.</summary>
    public static Result<(DateOnly From, DateOnly To)> Resolve(CreateAiSummaryRequest req, DateOnly today)
    {
        switch (req.Period?.Trim().ToUpperInvariant())
        {
            case "LAST_7_DAYS": return (today.AddDays(-6), today);
            case "LAST_30_DAYS": return (today.AddDays(-29), today);
            case "MONTH":
                var first = new DateOnly(today.Year, today.Month, 1);
                if (req.Month is { Length: > 0 } m &&
                    !DateOnly.TryParseExact(m + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out first))
                    return ApiError.Validation("month", "Use YYYY-MM.");
                if (first > today) return ApiError.Validation("month", "Must not be in the future.");
                var last = first.AddMonths(1).AddDays(-1);
                return (first, last < today ? last : today);
            case "CUSTOM":
                var v = new Validator()
                    .Check(req.From is not null, "from", "Required (YYYY-MM-DD).")
                    .Check(req.To is not null, "to", "Required (YYYY-MM-DD).");
                if (req is { From: { } f, To: { } t })
                    v.Check(t >= f && t.DayNumber - f.DayNumber < MaxDays, "to", $"On or after from, at most {MaxDays} days.")
                     .Check(t <= today, "to", "Must not be in the future.");
                if (!v.IsValid) return v.ToError();
                return (req.From!.Value, req.To!.Value);
            default:
                return ApiError.Validation("period", $"One of {string.Join(", ", Periods)}.");
        }
    }
}
