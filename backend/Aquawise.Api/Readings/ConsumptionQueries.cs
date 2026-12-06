using Aquawise.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Readings;

public sealed record ConsumptionTotal(decimal Liters, decimal? EstimatedCostPhp);

/// <summary>One zone-day from consumption_daily with the water rate in effect that day (null: no rate yet).</summary>
public sealed record ZoneDay(Guid ZoneId, DateOnly Date, decimal Liters, decimal MaxFlowLpm, decimal? RatePerM3)
{
    public decimal? CostPhp => ConsumptionQueries.Cost(Liters, RatePerM3);
}

/// <summary>
/// Liters and estimated cost from consumption_daily (FR-9.2, FR-9.3). Each day is priced
/// at the water rate in effect on that local date, so a rate change never re-prices the
/// past. No rate set yet → cost is null ("Rate not set", never ₱0).
/// </summary>
public static class ConsumptionQueries
{
    /// <summary>Totals for some zones over local dates [from, to] (inclusive).</summary>
    public static async Task<ConsumptionTotal> TotalAsync(AquawiseDbContext db, Guid facilityId, Guid[] zoneIds,
        DateOnly from, DateOnly to, CancellationToken ct)
    {
        var rows = await db.QueryAsync("""
            SELECT d.liters,
                   (SELECT w.rate_per_m3 FROM water_rates w
                    WHERE w.facility_id = @facility AND w.effective_from <= d.bucket_date
                    ORDER BY w.effective_from DESC LIMIT 1) AS rate
            FROM consumption_daily d
            WHERE d.zone_id = ANY(@zones) AND d.bucket_date BETWEEN @from AND @to
            """, r => (Liters: r.GetDecimal(0), Rate: r.Nullable<decimal>(1)), ct,
            ("facility", facilityId), ("zones", zoneIds), ("from", from), ("to", to));

        var liters = rows.Sum(r => r.Liters);
        var anyRate = rows.Any(r => r.Rate is not null) || await RateOnAsync(db, facilityId, to, ct) is not null;
        decimal? cost = anyRate
            ? Math.Round(rows.Sum(r => r.Liters / 1000m * (r.Rate ?? 0m)), 2, MidpointRounding.AwayFromZero)
            : null;
        return new ConsumptionTotal(Math.Round(liters, 3), cost);
    }

    /// <summary>The PHP per m³ in effect on a local date, or null when no rate is set.</summary>
    public static Task<decimal?> RateOnAsync(AquawiseDbContext db, Guid facilityId, DateOnly date, CancellationToken ct) =>
        db.WaterRates.AsNoTracking()
            .Where(w => w.FacilityId == facilityId && w.EffectiveFrom <= date)
            .OrderByDescending(w => w.EffectiveFrom)
            .Select(w => (decimal?)w.RatePerM3)
            .FirstOrDefaultAsync(ct);

    /// <summary>Every zone-day of a facility over local dates [from, to] (analytics, costs, reports).</summary>
    public static Task<List<ZoneDay>> DailyAsync(AquawiseDbContext db, Guid facilityId, DateOnly from, DateOnly to,
        CancellationToken ct) =>
        db.QueryAsync("""
            SELECT d.zone_id, d.bucket_date, d.liters, d.max_flow_lpm,
                   (SELECT w.rate_per_m3 FROM water_rates w
                    WHERE w.facility_id = @facility AND w.effective_from <= d.bucket_date
                    ORDER BY w.effective_from DESC LIMIT 1)
            FROM consumption_daily d
            JOIN zones z ON z.id = d.zone_id
            WHERE z.facility_id = @facility AND d.bucket_date BETWEEN @from AND @to
            ORDER BY d.bucket_date, z.code
            """, r => new ZoneDay(r.GetGuid(0), r.GetFieldValue<DateOnly>(1), r.GetDecimal(2), r.GetDecimal(3),
                r.Nullable<decimal>(4)), ct,
            ("facility", facilityId), ("from", from), ("to", to));

    /// <summary>Cost of several zone-days, each at its own day's rate; null when none of them had a rate.</summary>
    public static decimal? SumCost(IEnumerable<ZoneDay> days)
    {
        var priced = days.Where(d => d.RatePerM3 is not null).ToList();
        return priced.Count == 0
            ? null
            : Math.Round(priced.Sum(d => d.Liters / 1000m * d.RatePerM3!.Value), 2, MidpointRounding.AwayFromZero);
    }

    public static decimal? Cost(decimal liters, decimal? ratePerM3) =>
        ratePerM3 is { } rate ? Math.Round(liters / 1000m * rate, 2, MidpointRounding.AwayFromZero) : null;
}
