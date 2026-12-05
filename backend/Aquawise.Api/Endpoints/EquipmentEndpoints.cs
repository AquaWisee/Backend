using System.Linq.Expressions;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Microsoft.EntityFrameworkCore;
using QRCoder;

namespace Aquawise.Api.Endpoints;

/// <summary>Contract: docs/api-contract (Equipment). tank is set only for TANK, pump only for PUMP.</summary>
public sealed record EquipmentDto(Guid Id, Guid FacilityId, string Code, string Name, EquipmentType Type,
    ZoneRef? Zone, string? Brand, string? Model, string? SerialNo, string? LocationDescription,
    TankSpec? Tank, PumpSpec? Pump, DateOnly? InstalledAt, string? Notes, string QrPayload,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record EquipmentRequest(Guid FacilityId, Guid? ZoneId, string Code, string Name, EquipmentType Type,
    string? Brand, string? Model, string? SerialNo, string? LocationDescription,
    TankSpec? Tank, PumpSpec? Pump, DateOnly? InstalledAt, string? Notes);

/// <summary>PRD §6.4 Equipment, FR-11.4 (register + QR label), FR-7.5 (scan).</summary>
public static class EquipmentEndpoints
{
    public const string QrPrefix = "aquawise:equipment:";   // PRD §7.1 QR payload
    public const decimal DefaultPumpRunningAmps = 0.30m;    // PRD §4.1 / D2

    private static readonly Expression<Func<Equipment, EquipmentDto>> ToDto = e => new EquipmentDto(
        e.Id, e.FacilityId, e.Code, e.Name, e.Type,
        e.Zone == null ? null : new ZoneRef(e.Zone.Id, e.Zone.Code, e.Zone.Name, e.Zone.LocationDescription),
        e.Brand, e.Model, e.SerialNo, e.LocationDescription,
        e.Type == EquipmentType.Tank
            ? new TankSpec(e.TankCapacityLiters ?? 0, e.TankHeightCm ?? 0, e.SensorOffsetCm ?? 0)
            : null,
        e.Type == EquipmentType.Pump ? new PumpSpec(e.PumpRunningAmps ?? DefaultPumpRunningAmps) : null,
        e.InstalledAt, e.Notes, QrPrefix + e.Id, e.CreatedAt, e.UpdatedAt);

    private static readonly Dictionary<string, Expression<Func<Equipment, object?>>> SortKeys = new()
    {
        ["code"] = e => e.Code,
        ["name"] = e => e.Name,
        ["type"] = e => e.Type,
        ["createdAt"] = e => e.CreatedAt,
    };

    public static void MapEquipmentEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/equipment").WithTags("Equipment").RequireAuthorization();

        g.MapGet("/", async ([AsParameters] ListQuery q, Guid? facilityId, Guid? zoneId, string? type,
            AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            if (!ApiEnum.TryParse<EquipmentType>(type, out var equipmentType))
                return ApiError.Validation("type", ApiEnum.Allowed<EquipmentType>()).ToResult();
            var query = Visible(db, cu);
            if (facilityId is not null) query = query.Where(e => e.FacilityId == facilityId);
            if (zoneId is not null) query = query.Where(e => e.ZoneId == zoneId);
            if (equipmentType is not null) query = query.Where(e => e.Type == equipmentType);
            if (q.Search is { } s)
                query = query.Where(e => EF.Functions.ILike(e.Name, $"%{s}%") || EF.Functions.ILike(e.Code, $"%{s}%"));
            return Results.Ok(await q.ApplySort(query, SortKeys, "code").ToPagedAsync(q, ToDto, ct));
        }).WithSummary("List equipment (pumps, tanks, pipe sections, fixtures)");

        g.MapGet("/{id:guid}", async (Guid id, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            var dto = await Visible(db, cu).Where(e => e.Id == id).Select(ToDto).SingleOrDefaultAsync(ct);
            return dto is null ? ApiError.NotFound("Equipment").ToResult() : Results.Ok(dto);
        }).WithSummary("Get equipment");

        // FR-7.5: the mobile app scans a label and opens the equipment. Accepts the full
        // QR payload, a bare uuid, or the equipment code (e.g. LAU-PIPE-01).
        g.MapGet("/by-qr/{code}", async (string code, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            var raw = Uri.UnescapeDataString(code).Trim();
            if (raw.StartsWith(QrPrefix, StringComparison.OrdinalIgnoreCase)) raw = raw[QrPrefix.Length..];
            var query = Visible(db, cu);
            query = Guid.TryParse(raw, out var id)
                ? query.Where(e => e.Id == id)
                : query.Where(e => e.Code == raw.ToUpper());
            var dto = await query.Select(ToDto).SingleOrDefaultAsync(ct);
            return dto is null ? ApiError.NotFound("Equipment").ToResult() : Results.Ok(dto);
        }).WithSummary("Resolve a scanned QR code to equipment");

        g.MapGet("/{id:guid}/qr", async (Guid id, AquawiseDbContext db, ICurrentUser cu, int? size, CancellationToken ct) =>
        {
            var e = await Visible(db, cu).Where(x => x.Id == id)
                .Select(x => new { x.Id, x.Code }).SingleOrDefaultAsync(ct);
            if (e is null) return ApiError.NotFound("Equipment").ToResult();

            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(QrPrefix + e.Id, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(Math.Clamp(size ?? 10, 4, 40));
            return Results.File(png, "image/png", $"{e.Code}-qr.png");
        }).WithSummary("QR label PNG (payload aquawise:equipment:<id>); size = pixels per module");

        g.MapPost("/", async (EquipmentRequest req, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            var v = await ValidateAsync(req, db, ct);
            if (!v.IsValid) return v.ToError().ToResult();
            var e = new Equipment { Id = Guid.CreateVersion7() };
            Apply(e, req);
            db.Equipment.Add(e);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/equipment/{e.Id}", await LoadDto(db, cu, e.Id, ct));
        }).RequireAuthorization(Policies.Admin).WithSummary("Register equipment");

        g.MapPut("/{id:guid}", async (Guid id, EquipmentRequest req, AquawiseDbContext db, ICurrentUser cu,
            Monitoring.MonitoringConfigCache monitoring, CancellationToken ct) =>
        {
            var e = await db.Equipment.SingleOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct);
            if (e is null) return ApiError.NotFound("Equipment").ToResult();
            var v = await ValidateAsync(req, db, ct);
            v.Check(req.FacilityId == e.FacilityId, "facilityId", "Equipment cannot move to another facility.");
            if (e.Type != req.Type &&
                await db.SensorChannels.AnyAsync(c => c.EquipmentId == id && c.DeletedAt == null, ct))
                v.Add("type", "Unlink the sensor channels before changing the equipment type.");
            if (!v.IsValid) return v.ToError().ToResult();
            Apply(e, req);
            await db.SaveChangesAsync(ct);
            monitoring.Invalidate();   // names and pump running amps feed the rules engine
            return Results.Ok(await LoadDto(db, cu, id, ct));
        }).RequireAuthorization(Policies.Admin).WithSummary("Update equipment");
    }

    private static IQueryable<Equipment> Visible(AquawiseDbContext db, ICurrentUser cu)
    {
        var visible = db.VisibleFacilityIds(cu);
        return db.Equipment.AsNoTracking().Where(e => e.DeletedAt == null && visible.Contains(e.FacilityId));
    }

    private static Task<EquipmentDto> LoadDto(AquawiseDbContext db, ICurrentUser cu, Guid id, CancellationToken ct) =>
        Visible(db, cu).Where(e => e.Id == id).Select(ToDto).SingleAsync(ct);

    private static async Task<Validator> ValidateAsync(EquipmentRequest r, AquawiseDbContext db, CancellationToken ct)
    {
        var v = new Validator()
            .Require("code", r.Code, 30)
            .Require("name", r.Name, 120)
            .MaxLength("brand", r.Brand, 80)
            .MaxLength("model", r.Model, 80)
            .MaxLength("serialNo", r.SerialNo, 80);

        if (!await db.Facilities.AnyAsync(f => f.Id == r.FacilityId && f.DeletedAt == null, ct))
            v.Add("facilityId", "Facility does not exist.");
        if (r.ZoneId is { } z &&
            !await db.Zones.AnyAsync(x => x.Id == z && x.FacilityId == r.FacilityId && x.DeletedAt == null, ct))
            v.Add("zoneId", "Zone does not exist in this facility.");

        if (r.Type == EquipmentType.Tank)   // FR-4.1 needs the geometry
        {
            if (r.Tank is null)
                v.Add("tank", "Required for a tank: capacityLiters, heightCm and sensorOffsetCm.");
            else
            {
                v.Check(r.Tank.CapacityLiters > 0, "tank.capacityLiters", "Must be greater than 0.");
                v.Check(r.Tank.HeightCm > 0, "tank.heightCm", "Must be greater than 0.");
                v.Check(r.Tank.SensorOffsetCm >= 0, "tank.sensorOffsetCm",
                    "Distance from the sensor face down to the full-water line (at least 25 for the JSN-SR04T).");
            }
        }
        if (r.Type == EquipmentType.Pump && r.Pump is not null)
            v.Check(r.Pump.RunningAmps > 0, "pump.runningAmps", "Must be greater than 0.");
        return v;
    }

    private static void Apply(Equipment e, EquipmentRequest r)
    {
        e.FacilityId = r.FacilityId;
        e.ZoneId = r.ZoneId;
        e.Code = r.Code.Trim().ToUpperInvariant();
        e.Name = r.Name.Trim();
        e.Type = r.Type;
        e.Brand = Clean(r.Brand);
        e.Model = Clean(r.Model);
        e.SerialNo = Clean(r.SerialNo);
        e.LocationDescription = Clean(r.LocationDescription);
        e.InstalledAt = r.InstalledAt;
        e.Notes = Clean(r.Notes);

        var tank = r.Type == EquipmentType.Tank ? r.Tank : null;
        e.TankCapacityLiters = tank?.CapacityLiters;
        e.TankHeightCm = tank?.HeightCm;
        e.SensorOffsetCm = tank?.SensorOffsetCm;
        e.PumpRunningAmps = r.Type == EquipmentType.Pump ? r.Pump?.RunningAmps ?? DefaultPumpRunningAmps : null;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
