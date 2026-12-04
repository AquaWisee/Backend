using System.Text.RegularExpressions;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

public sealed record ChannelDto(Guid Id, Guid DeviceId, string ChannelKey, ChannelType Type, string? Model,
    Guid? ZoneId, Guid? EquipmentId, string? LocationDescription, decimal? ActiveKFactor, ChannelHealth Health,
    DateTimeOffset? LastReadingAt, RecordStatus Status);

public sealed record DeviceDto(Guid Id, Guid FacilityId, string DeviceCode, string Name, DeviceStatus Status,
    string? FirmwareVersion, string? IpAddress, short? Rssi, DateTimeOffset? LastSeenAt,
    DateTimeOffset? LastHeartbeatAt, bool HasCredentials, IReadOnlyList<ChannelDto> Channels,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record CreateDeviceRequest(Guid FacilityId, string DeviceCode, string Name);
public sealed record UpdateDeviceRequest(string Name);

public sealed record ChannelRequest(string ChannelKey, ChannelType Type, string? Model, Guid? ZoneId,
    Guid? EquipmentId, string? LocationDescription);

public sealed record UpdateChannelRequest(string? Model, Guid? ZoneId, Guid? EquipmentId,
    string? LocationDescription, RecordStatus? Status);

/// <summary>PRD §6.4 Devices, FR-11.5, US-16.</summary>
public static partial class DeviceEndpoints
{
    public const decimal NominalKFactor = 450m;   // YF-S201 datasheet, until calibrated (§4.1)

    [GeneratedRegex("^[A-Z0-9-]{3,30}$")]
    private static partial Regex DeviceCodePattern();

    [GeneratedRegex("^[A-Z][0-9]{1,3}$")]
    private static partial Regex ChannelKeyPattern();

    public static void MapDeviceEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/devices").WithTags("Devices").RequireAuthorization(Policies.Admin);

        g.MapGet("/", async (Guid? facilityId, AquawiseDbContext db, CancellationToken ct) =>
        {
            var query = db.Devices.AsNoTracking().Where(d => d.DeletedAt == null);
            if (facilityId is not null) query = query.Where(d => d.FacilityId == facilityId);
            var devices = await query.Include(d => d.Channels.Where(c => c.DeletedAt == null))
                .OrderBy(d => d.DeviceCode).ToListAsync(ct);
            return Results.Ok(devices.Select(ToDto));
        }).WithSummary("List monitoring nodes with their channels");

        // Device status strip (FR-2.4) is for all web roles, so it sits outside the admin group.
        api.MapGet("/devices/health", async (Guid? facilityId, AquawiseDbContext db, ICurrentUser cu,
            CancellationToken ct) =>
        {
            var visible = db.VisibleFacilityIds(cu);
            var query = db.Devices.AsNoTracking().Where(d => d.DeletedAt == null && visible.Contains(d.FacilityId));
            if (facilityId is not null) query = query.Where(d => d.FacilityId == facilityId);
            var rows = await query.OrderBy(d => d.DeviceCode).Select(d => new
            {
                d.Id, d.FacilityId, d.DeviceCode, d.Name, d.Status, d.LastSeenAt, d.LastHeartbeatAt, d.Rssi,
                d.FirmwareVersion,
                Channels = d.Channels.Where(c => c.DeletedAt == null).OrderBy(c => c.ChannelKey)
                    .Select(c => new { c.Id, c.ChannelKey, c.Type, c.Health, c.LastReadingAt }).ToList(),
            }).ToListAsync(ct);
            return Results.Ok(rows);
        }).WithTags("Devices").RequireAuthorization(Policies.WebStaff)
          .WithSummary("Node and channel status for the dashboard strip (FR-2.4)");

        g.MapGet("/{id:guid}", async (Guid id, AquawiseDbContext db, CancellationToken ct) =>
        {
            var d = await Load(db, id, ct);
            return d is null ? ApiError.NotFound("Device").ToResult() : Results.Ok(ToDto(d));
        }).WithSummary("Get a node");

        g.MapPost("/", async (CreateDeviceRequest req, AquawiseDbContext db, CancellationToken ct) =>
        {
            var code = (req.DeviceCode ?? "").Trim().ToUpperInvariant();
            var v = new Validator().Require("name", req.Name, 80)
                .Check(DeviceCodePattern().IsMatch(code), "deviceCode",
                    "Uppercase letters, digits and dashes, 3 to 30 characters (e.g. NODE-03).");
            if (!await db.Facilities.AnyAsync(f => f.Id == req.FacilityId && f.DeletedAt == null, ct))
                v.Add("facilityId", "Facility does not exist.");
            if (!v.IsValid) return v.ToError().ToResult();

            var d = new Device { Id = Guid.CreateVersion7(), FacilityId = req.FacilityId, DeviceCode = code, Name = req.Name.Trim() };
            db.Devices.Add(d);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/devices/{d.Id}", ToDto(d));
        }).WithSummary("Register a node. Issue its broker credential with scripts/mqtt-add-device.sh");

        g.MapPut("/{id:guid}", async (Guid id, UpdateDeviceRequest req, AquawiseDbContext db, CancellationToken ct) =>
        {
            var v = new Validator().Require("name", req.Name, 80);
            if (!v.IsValid) return v.ToError().ToResult();
            var d = await Load(db, id, ct, track: true);
            if (d is null) return ApiError.NotFound("Device").ToResult();
            d.Name = req.Name.Trim();
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToDto(d));
        }).WithSummary("Rename a node (the device code is burned into firmware and cannot change)");

        // ---------------------------------------------------------------- channels
        g.MapGet("/{id:guid}/channels", async (Guid id, AquawiseDbContext db, CancellationToken ct) =>
        {
            var d = await Load(db, id, ct);
            return d is null ? ApiError.NotFound("Device").ToResult() : Results.Ok(d.Channels.Select(ToChannelDto));
        }).WithSummary("Sensor channels of a node");

        g.MapPost("/{id:guid}/channels", async (Guid id, ChannelRequest req, AquawiseDbContext db, ICurrentUser cu,
            CancellationToken ct) =>
        {
            var d = await Load(db, id, ct, track: true);
            if (d is null) return ApiError.NotFound("Device").ToResult();

            var key = (req.ChannelKey ?? "").Trim().ToUpperInvariant();
            var v = new Validator()
                .Check(ChannelKeyPattern().IsMatch(key), "channelKey", "A letter and 1-3 digits, e.g. F1, T1, P1, W1.")
                .Check(d.Channels.All(c => c.ChannelKey != key), "channelKey", $"{key} already exists on this node.")
                .MaxLength("model", req.Model, 40);
            await ValidateLinks(v, db, d.FacilityId, req.Type, req.ZoneId, req.EquipmentId, ct);
            if (!v.IsValid) return v.ToError().ToResult();

            var c = new SensorChannel
            {
                Id = Guid.CreateVersion7(),
                DeviceId = d.Id,
                ChannelKey = key,
                Type = req.Type,
                Model = Clean(req.Model),
                ZoneId = req.ZoneId,
                EquipmentId = req.EquipmentId,
                LocationDescription = Clean(req.LocationDescription),
                ActiveKFactor = req.Type == ChannelType.Flow ? NominalKFactor : null,
            };
            db.SensorChannels.Add(c);
            if (c.Type == ChannelType.Flow)   // first row of the K-factor history (FR-8.3)
                db.CalibrationFactors.Add(new CalibrationFactor
                {
                    Id = Guid.CreateVersion7(), ChannelId = c.Id, KFactor = NominalKFactor,
                    EffectiveFrom = DateTimeOffset.UtcNow, AppliedBy = cu.UserId,
                    Note = "Nominal YF-S201 datasheet value (not calibrated)",
                });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/devices/{d.Id}/channels/{c.Id}", ToChannelDto(c));
        }).WithSummary("Add a sensor channel and map it to a zone and/or equipment");

        g.MapPut("/{id:guid}/channels/{channelId:guid}", async (Guid id, Guid channelId, UpdateChannelRequest req,
            AquawiseDbContext db, CancellationToken ct) =>
        {
            var c = await db.SensorChannels.Include(x => x.Device)
                .SingleOrDefaultAsync(x => x.Id == channelId && x.DeviceId == id && x.DeletedAt == null, ct);
            if (c is null) return ApiError.NotFound("Channel").ToResult();

            var v = new Validator().MaxLength("model", req.Model, 40);
            await ValidateLinks(v, db, c.Device.FacilityId, c.Type, req.ZoneId, req.EquipmentId, ct);
            if (!v.IsValid) return v.ToError().ToResult();

            // New readings use the new mapping; stored readings keep the zone they were taken in.
            c.Model = Clean(req.Model);
            c.ZoneId = req.ZoneId;
            c.EquipmentId = req.EquipmentId;
            c.LocationDescription = Clean(req.LocationDescription);
            if (req.Status is { } s) c.Status = s;
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToChannelDto(c));
        }).WithSummary("Re-map or deactivate a channel");
    }

    private static async Task ValidateLinks(Validator v, AquawiseDbContext db, Guid facilityId, ChannelType type,
        Guid? zoneId, Guid? equipmentId, CancellationToken ct)
    {
        if (zoneId is { } z &&
            !await db.Zones.AnyAsync(x => x.Id == z && x.FacilityId == facilityId && x.DeletedAt == null, ct))
            v.Add("zoneId", "Zone does not exist in the node's facility.");

        EquipmentType? equipmentType = null;
        if (equipmentId is { } e)
        {
            equipmentType = await db.Equipment
                .Where(x => x.Id == e && x.FacilityId == facilityId && x.DeletedAt == null)
                .Select(x => (EquipmentType?)x.Type).SingleOrDefaultAsync(ct);
            if (equipmentType is null) v.Add("equipmentId", "Equipment does not exist in the node's facility.");
        }

        switch (type)
        {
            case ChannelType.Flow:
                v.Check(zoneId is not null, "zoneId", "A flow channel measures a zone; zoneId is required.");
                break;
            case ChannelType.TankLevel:
                RequireEquipment(EquipmentType.Tank,
                    "A tank-level channel must link to TANK equipment (its geometry converts cm to level).");
                break;
            case ChannelType.PumpCurrent:
                RequireEquipment(EquipmentType.Pump, "A pump-current channel must link to PUMP equipment.");
                break;
        }

        void RequireEquipment(EquipmentType expected, string message)
        {
            if (equipmentId is null) v.Add("equipmentId", message);
            else if (equipmentType is { } actual && actual != expected) v.Add("equipmentId", message);
        }
    }

    private static Task<Device?> Load(AquawiseDbContext db, Guid id, CancellationToken ct, bool track = false)
    {
        var q = db.Devices.Include(d => d.Channels.Where(c => c.DeletedAt == null).OrderBy(c => c.ChannelKey))
            .Where(d => d.Id == id && d.DeletedAt == null);
        return (track ? q : q.AsNoTracking()).SingleOrDefaultAsync(ct);
    }

    private static DeviceDto ToDto(Device d) => new(d.Id, d.FacilityId, d.DeviceCode, d.Name, d.Status,
        d.FirmwareVersion, d.IpAddress, d.Rssi, d.LastSeenAt, d.LastHeartbeatAt, d.MqttPasswordHash is not null,
        d.Channels.OrderBy(c => c.ChannelKey).Select(ToChannelDto).ToList(), d.CreatedAt, d.UpdatedAt);

    private static ChannelDto ToChannelDto(SensorChannel c) => new(c.Id, c.DeviceId, c.ChannelKey, c.Type, c.Model,
        c.ZoneId, c.EquipmentId, c.LocationDescription, c.ActiveKFactor, c.Health, c.LastReadingAt, c.Status);

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
