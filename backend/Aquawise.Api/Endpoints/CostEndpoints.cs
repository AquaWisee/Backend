using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Readings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Aquawise.Api.Endpoints;

public sealed record WaterRateDto(Guid Id, decimal RatePerM3, DateOnly EffectiveFrom, string? Note, UserRef CreatedBy,
    DateTimeOffset CreatedAt);

public sealed record WaterRateRequest(decimal? RatePerM3, DateOnly? EffectiveFrom, string? Note);

public sealed record PeriodTotal(DateOnly From, DateOnly To, decimal Liters, decimal? EstimatedCostPhp);

public sealed record ZoneCost(ZoneRef Zone, decimal Liters, decimal? EstimatedCostPhp, decimal PreviousLiters);

public sealed record DayCost(DateOnly Date, decimal Liters, decimal? EstimatedCostPhp);

/// <summary>
/// FR-9.2 and FR-9.4: one period of a facility against the period of the same length just
/// before it. Each day is priced at the rate in effect that day; null cost = "Rate not set".
/// </summary>
public sealed record CostSummary(Guid FacilityId, ConsumptionPeriod? Period, DateOnly From, DateOnly To,
    decimal? CurrentRatePerM3, decimal Liters, decimal CubicMeters, decimal? EstimatedCostPhp, PeriodTotal Previous,
    decimal? LitersChangePct, IReadOnlyList<ZoneCost> Zones, IReadOnlyList<DayCost> Days, string Notice);

/// <summary>F9 water rates and cost estimates. Facility Manager only (permission matrix).</summary>
public static class CostEndpoints
{
    /// <summary>FR-9.3: shown wherever a cost is shown.</summary>
    public const string EstimateNotice =
        "Estimated from recorded use and the water rate entered in AQUAWISE. It may differ from the utility bill.";

    public static void MapCostEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/facilities/{id:guid}").WithTags("Costs").RequireAuthorization(Policies.FacilityManager);

        g.MapGet("/water-rates", async (Guid id, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            if (!await db.CanSeeFacilityAsync(cu, id, ct)) return ApiError.NotFound("Facility").ToResult();
            return Results.Ok(await Rates(db, id).ToListAsync(ct));
        }).WithSummary("Water rate history, newest first");

        g.MapPost("/water-rates", async (Guid id, WaterRateRequest req, AquawiseDbContext db, ICurrentUser cu,
            CancellationToken ct) =>
        {
            if (!await db.CanSeeFacilityAsync(cu, id, ct)) return ApiError.NotFound("Facility").ToResult();
            var tz = LocalTime.Zone(await ReadingEndpoints.FacilityZoneAsync(db, id, ct));
            var today = LocalTime.Date(DateTimeOffset.UtcNow, tz);
            var effective = req.EffectiveFrom ?? today;
            var first = !await db.WaterRates.AnyAsync(w => w.FacilityId == id, ct);

            // FR-9.1, US-06: past estimates keep the rate that applied, so a new rate starts today or later.
            // The first rate may be backdated to price what was recorded before it was entered.
            var v = new Validator()
                .Check(req.RatePerM3 is > 0 and < 100_000, "ratePerM3", "PHP per cubic meter, above 0.")
                .Check(first || effective >= today, "effectiveFrom", "Must be today or later; past estimates keep their rate.")
                .MaxLength("note", req.Note, 500);
            if (!v.IsValid) return v.ToError().ToResult();

            var rate = new WaterRate
            {
                Id = Guid.CreateVersion7(), FacilityId = id, RatePerM3 = req.RatePerM3!.Value, EffectiveFrom = effective,
                Note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim(), CreatedBy = cu.UserId!.Value,
            };
            db.WaterRates.Add(rate);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return ApiError.Conflict("DUPLICATE", $"A rate already starts on {effective:yyyy-MM-dd}.").ToResult();
            }
            return Results.Created($"/api/facilities/{id}/water-rates", await Rates(db, id, rate.Id).FirstAsync(ct));
        }).WithSummary("Set the water rate (PHP per m³) from a date");

        g.MapGet("/costs", async (Guid id, string? period, DateOnly? from, DateOnly? to, AquawiseDbContext db,
            ICurrentUser cu, CancellationToken ct) =>
        {
            if (!await db.CanSeeFacilityAsync(cu, id, ct)) return ApiError.NotFound("Facility").ToResult();
            if (!ApiEnum.TryParse<ConsumptionPeriod>(period, out var p))
                return ApiError.Validation("period", ApiEnum.Allowed<ConsumptionPeriod>()).ToResult();

            var tz = LocalTime.Zone(await ReadingEndpoints.FacilityZoneAsync(db, id, ct));
            var today = LocalTime.Date(DateTimeOffset.UtcNow, tz);
            // from/to (local dates) pick a custom range; otherwise TODAY, WEEK (from Monday) or MONTH.
            var (f, t) = from is { } cf && to is { } cto ? (cf, cto)
                : ReadingEndpoints.PeriodDates(p ?? ConsumptionPeriod.Month, today);
            if (t < f || t.DayNumber - f.DayNumber > 366)
                return ApiError.Validation("to", "Must be on or after from, at most a year later.").ToResult();
            return Results.Ok(await SummaryAsync(db, id, from is null || to is null ? p ?? ConsumptionPeriod.Month : null,
                f, t, today, ct));
        }).WithSummary("Consumption and estimated cost per zone and per day, compared with the previous period");
    }

    public static async Task<CostSummary> SummaryAsync(AquawiseDbContext db, Guid facilityId, ConsumptionPeriod? period,
        DateOnly from, DateOnly to, DateOnly today, CancellationToken ct)
    {
        var length = to.DayNumber - from.DayNumber + 1;
        var prevFrom = from.AddDays(-length);
        var rows = await ConsumptionQueries.DailyAsync(db, facilityId, prevFrom, to, ct);
        var current = rows.Where(r => r.Date >= from).ToList();
        var previous = rows.Where(r => r.Date < from).ToList();

        var zones = await db.Zones.AsNoTracking()
            .Where(z => z.FacilityId == facilityId && z.DeletedAt == null).OrderBy(z => z.Code)
            .Select(z => new ZoneRef(z.Id, z.Code, z.Name, z.LocationDescription)).ToListAsync(ct);
        var zoneCosts = zones.Select(z =>
        {
            var mine = current.Where(r => r.ZoneId == z.Id).ToList();
            return new ZoneCost(z, mine.Sum(r => r.Liters), ConsumptionQueries.SumCost(mine),
                previous.Where(r => r.ZoneId == z.Id).Sum(r => r.Liters));
        }).ToList();
        var days = Enumerable.Range(0, length).Select(i => from.AddDays(i)).Select(d =>
        {
            var day = current.Where(r => r.Date == d).ToList();
            return new DayCost(d, day.Sum(r => r.Liters), ConsumptionQueries.SumCost(day));
        }).ToList();

        var liters = current.Sum(r => r.Liters);
        var prevLiters = previous.Sum(r => r.Liters);
        return new CostSummary(facilityId, period, from, to,
            await ConsumptionQueries.RateOnAsync(db, facilityId, today, ct),
            liters, Math.Round(liters / 1000m, 3), ConsumptionQueries.SumCost(current),
            new PeriodTotal(prevFrom, from.AddDays(-1), prevLiters, ConsumptionQueries.SumCost(previous)),
            prevLiters == 0 ? null : Math.Round((liters - prevLiters) / prevLiters * 100, 1),
            zoneCosts, days, EstimateNotice);
    }

    private static IQueryable<WaterRateDto> Rates(AquawiseDbContext db, Guid facilityId, Guid? rateId = null) =>
        db.WaterRates.AsNoTracking().Where(w => w.FacilityId == facilityId && (rateId == null || w.Id == rateId))
            .OrderByDescending(w => w.EffectiveFrom)
            .Select(w => new WaterRateDto(w.Id, w.RatePerM3, w.EffectiveFrom, w.Note,
                db.Users.Where(u => u.Id == w.CreatedBy).Select(u => new UserRef(u.Id, u.FirstName + " " + u.LastName)).First(),
                w.CreatedAt));
}
