using Aquawise.Api.Data;
using Aquawise.Api.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Readings;

/// <summary>Contract §4 "The reading object": tiles, latest-readings lists and reading.received.</summary>
public sealed record ReadingDto(Guid ChannelId, string ChannelKey, ChannelType ChannelType, Guid? ZoneId,
    Guid? EquipmentId, DateTimeOffset DeviceTs, decimal Value, string Unit, decimal? Liters, decimal? VolumeLiters,
    bool? PumpRunning, bool Stale);

public static class ReadingMapping
{
    /// <summary>
    /// sensor_readings stores liters in value for FLOW (and L/min in flow_lpm); the API's
    /// value is always the gauge number: L/min, %, A or wet.
    /// </summary>
    public static ReadingDto ToDto(Guid channelId, string channelKey, ChannelType type, Guid? zoneId,
        Guid? equipmentId, DateTimeOffset deviceTs, decimal value, decimal? flowLpm, decimal? volumeLiters,
        decimal? pumpRunningAmps, DateTimeOffset staleBefore) => type switch
    {
        ChannelType.Flow => new(channelId, channelKey, type, zoneId, equipmentId, deviceTs, flowLpm ?? 0m, "L/min",
            value, null, null, deviceTs < staleBefore),
        ChannelType.TankLevel => new(channelId, channelKey, type, zoneId, equipmentId, deviceTs, value, "%",
            null, volumeLiters, null, deviceTs < staleBefore),
        ChannelType.PumpCurrent => new(channelId, channelKey, type, zoneId, equipmentId, deviceTs, value, "A",
            null, null, value >= (pumpRunningAmps ?? EquipmentEndpoints.DefaultPumpRunningAmps), deviceTs < staleBefore),
        _ => new(channelId, channelKey, type, zoneId, equipmentId, deviceTs, value, "wet",
            null, null, null, deviceTs < staleBefore),
    };

    /// <summary>Latest reading of each active channel matching <paramref name="channels"/>, ordered by channel key.</summary>
    public static async Task<List<ReadingDto>> LatestAsync(AquawiseDbContext db, IQueryable<SensorChannel> channels,
        DateTimeOffset staleBefore, CancellationToken ct)
    {
        var rows = await channels
            .Where(c => c.DeletedAt == null && c.Status == RecordStatus.Active && c.Device.DeletedAt == null)
            .Select(c => new
            {
                c.Id, c.ChannelKey, c.Type, c.ZoneId, c.EquipmentId,
                PumpAmps = c.Equipment == null ? null : c.Equipment.PumpRunningAmps,
                Last = db.SensorReadings.Where(r => r.ChannelId == c.Id)
                    .OrderByDescending(r => r.DeviceTs)
                    .Select(r => new { r.DeviceTs, r.Value, r.FlowLpm, r.VolumeLiters })
                    .FirstOrDefault(),
            })
            .OrderBy(c => c.ChannelKey)
            .ToListAsync(ct);

        return rows.Where(r => r.Last != null)
            .Select(r => ToDto(r.Id, r.ChannelKey, r.Type, r.ZoneId, r.EquipmentId, r.Last!.DeviceTs, r.Last.Value,
                r.Last.FlowLpm, r.Last.VolumeLiters, r.PumpAmps, staleBefore))
            .ToList();
    }
}
