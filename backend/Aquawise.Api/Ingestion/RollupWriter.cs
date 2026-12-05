using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Ingestion;

/// <summary>
/// FR-1.11 roll-ups and FR-4.7 pump runs, written in the same transaction as the reading.
/// Called only for readings that were actually inserted, so a resent buffered message
/// (skipped by ON CONFLICT DO NOTHING) is never counted twice: roll-up totals always equal
/// SUM(sensor_readings.value) (US-02).
/// </summary>
public sealed class RollupWriter(AquawiseDbContext db)
{
    /// <summary>Adds one FLOW reading to its zone's UTC hour and local day. Returns today's liters for the zone.</summary>
    public async Task<decimal> AddFlowAsync(Guid zoneId, DateTimeOffset deviceTs, DateOnly localDate, decimal liters,
        decimal flowLpm, decimal intervalS, CancellationToken ct)
    {
        var flowSeconds = flowLpm > 0 ? (int)Math.Round(intervalS, MidpointRounding.AwayFromZero) : 0;

        await db.ExecuteAsync("""
            INSERT INTO consumption_hourly AS h (zone_id, bucket_start, liters, max_flow_lpm, flow_seconds)
            VALUES (@zone, @bucket, @liters, @lpm, @secs)
            ON CONFLICT (zone_id, bucket_start) DO UPDATE
               SET liters       = h.liters + EXCLUDED.liters,
                   max_flow_lpm = GREATEST(h.max_flow_lpm, EXCLUDED.max_flow_lpm),
                   flow_seconds = h.flow_seconds + EXCLUDED.flow_seconds
            """, ct,
            ("zone", zoneId), ("bucket", LocalTime.StartOfHourUtc(deviceTs)), ("liters", liters), ("lpm", flowLpm),
            ("secs", flowSeconds));

        return await db.QuerySingleAsync("""
            INSERT INTO consumption_daily AS d (zone_id, bucket_date, liters, max_flow_lpm, flow_seconds)
            VALUES (@zone, @day, @liters, @lpm, @secs)
            ON CONFLICT (zone_id, bucket_date) DO UPDATE
               SET liters       = d.liters + EXCLUDED.liters,
                   max_flow_lpm = GREATEST(d.max_flow_lpm, EXCLUDED.max_flow_lpm),
                   flow_seconds = d.flow_seconds + EXCLUDED.flow_seconds
            RETURNING liters
            """, r => r.GetDecimal(0), ct,
            ("zone", zoneId), ("day", localDate), ("liters", liters), ("lpm", flowLpm), ("secs", flowSeconds));
    }

    public sealed record PumpChange(DateTimeOffset? OpenRunStartedAt, DateTimeOffset? StartedAt, bool Stopped);

    /// <summary>
    /// Opens a pump run when the pump goes from stopped to running and closes it with
    /// duration and average amps when it stops (at most one open run per pump, REVIEW R18).
    /// </summary>
    public async Task<PumpChange> ApplyPumpAsync(Guid equipmentId, Guid channelId, DateTimeOffset deviceTs,
        bool running, CancellationToken ct)
    {
        var open = await db.PumpRuns.SingleOrDefaultAsync(p => p.EquipmentId == equipmentId && p.StoppedAt == null, ct);

        if (running && open is null)
        {
            db.PumpRuns.Add(new PumpRun { Id = Guid.NewGuid(), EquipmentId = equipmentId, StartedAt = deviceTs });
            return new PumpChange(deviceTs, deviceTs, false);
        }

        if (!running && open is not null && deviceTs >= open.StartedAt)
        {
            var avg = await db.SensorReadings
                .Where(r => r.ChannelId == channelId && r.DeviceTs >= open.StartedAt && r.DeviceTs < deviceTs)
                .AverageAsync(r => (decimal?)r.Value, ct);
            open.StoppedAt = deviceTs;
            open.DurationS = (int)(deviceTs - open.StartedAt).TotalSeconds;
            open.AvgAmps = avg is null ? null : Math.Round(avg.Value, 2, MidpointRounding.AwayFromZero);
            return new PumpChange(null, null, true);
        }

        return new PumpChange(open?.StartedAt, null, false);
    }
}
