using System.Globalization;
using System.Linq.Expressions;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

public sealed record FacilityDto(Guid Id, string Code, string Name, string? Type, string? Address, string TimeZone,
    RecordStatus Status, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record FacilityRequest(string Code, string Name, string? Type, string? Address, string? TimeZone,
    RecordStatus? Status);

/// <summary>Quiet hours are local "HH:mm" in the facility's time zone; start after end crosses midnight.</summary>
public sealed record ZoneDto(Guid Id, Guid FacilityId, string Code, string Name, string? LocationDescription,
    string? QuietHoursStart, string? QuietHoursEnd, decimal? DailyLimitLiters, RecordStatus Status,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record ZoneRequest(string Code, string Name, string? LocationDescription, string? QuietHoursStart,
    string? QuietHoursEnd, decimal? DailyLimitLiters, RecordStatus? Status);

/// <summary>PRD §6.4 Facilities and zones, FR-11.3.</summary>
public static class Facilities
{
    private static readonly Expression<Func<Facility, FacilityDto>> ToDto = f => new FacilityDto(
        f.Id, f.Code, f.Name, f.Type, f.Address, f.TimeZone, f.Status, f.CreatedAt, f.UpdatedAt);

    private static readonly Func<Facility, FacilityDto> ToDtoFn = ToDto.Compile();

    private static ZoneDto ToZoneDto(Zone z) => new(z.Id, z.FacilityId, z.Code, z.Name, z.LocationDescription,
        z.QuietHoursStart?.ToString("HH:mm", CultureInfo.InvariantCulture),
        z.QuietHoursEnd?.ToString("HH:mm", CultureInfo.InvariantCulture),
        z.DailyLimitLiters, z.Status, z.CreatedAt, z.UpdatedAt);

    private static readonly Dictionary<string, Expression<Func<Facility, object?>>> SortKeys = new()
    {
        ["code"] = f => f.Code,
        ["name"] = f => f.Name,
        ["createdAt"] = f => f.CreatedAt,
    };

    public static void MapFacilityEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/facilities").WithTags("Facilities and zones").RequireAuthorization();

        g.MapGet("/", async ([AsParameters] ListQuery q, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            var visible = db.VisibleFacilityIds(cu);
            var query = db.Facilities.AsNoTracking().Where(f => f.DeletedAt == null && visible.Contains(f.Id));
            if (q.Search is { } s)
                query = query.Where(f => EF.Functions.ILike(f.Name, $"%{s}%") || EF.Functions.ILike(f.Code, $"%{s}%"));
            return Results.Ok(await q.ApplySort(query, SortKeys, "name").ToPagedAsync(q, ToDto, ct));
        }).WithSummary("Facilities the caller can see (FR-2.6 facility switcher)");

        g.MapGet("/{id:guid}", async (Guid id, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            if (!await db.CanSeeFacilityAsync(cu, id, ct)) return ApiError.NotFound("Facility").ToResult();
            var dto = await db.Facilities.AsNoTracking().Where(f => f.Id == id && f.DeletedAt == null)
                .Select(ToDto).SingleOrDefaultAsync(ct);
            return dto is null ? ApiError.NotFound("Facility").ToResult() : Results.Ok(dto);
        }).WithSummary("Get a facility");

        g.MapPost("/", async (FacilityRequest req, AquawiseDbContext db, CancellationToken ct) =>
        {
            var v = ValidateFacility(req);
            if (!v.IsValid) return v.ToError().ToResult();
            var f = new Facility { Id = Guid.CreateVersion7() };
            ApplyFacility(f, req);
            db.Facilities.Add(f);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/facilities/{f.Id}", ToDtoFn(f));
        }).RequireAuthorization(Policies.Admin).WithSummary("Create a facility");

        g.MapPut("/{id:guid}", async (Guid id, FacilityRequest req, AquawiseDbContext db, CancellationToken ct) =>
        {
            var f = await db.Facilities.SingleOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct);
            if (f is null) return ApiError.NotFound("Facility").ToResult();
            var v = ValidateFacility(req);
            if (!v.IsValid) return v.ToError().ToResult();
            ApplyFacility(f, req);
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToDtoFn(f));
        }).RequireAuthorization(Policies.Admin).WithSummary("Update a facility");

        // ---------------------------------------------------------------- zones
        g.MapGet("/{id:guid}/zones", async (Guid id, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            if (!await db.CanSeeFacilityAsync(cu, id, ct)) return ApiError.NotFound("Facility").ToResult();
            var zones = await db.Zones.AsNoTracking().Where(z => z.FacilityId == id && z.DeletedAt == null)
                .OrderBy(z => z.Code).ToListAsync(ct);
            return Results.Ok(zones.Select(ToZoneDto));
        }).WithSummary("Zones of a facility");

        g.MapPost("/{id:guid}/zones", async (Guid id, ZoneRequest req, AquawiseDbContext db, CancellationToken ct) =>
        {
            if (!await db.Facilities.AnyAsync(f => f.Id == id && f.DeletedAt == null, ct))
                return ApiError.NotFound("Facility").ToResult();
            var (v, start, end) = ValidateZone(req);
            if (!v.IsValid) return v.ToError().ToResult();

            var z = new Zone { Id = Guid.CreateVersion7(), FacilityId = id };
            ApplyZone(z, req, start, end);
            db.Zones.Add(z);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/zones/{z.Id}", ToZoneDto(z));
        }).RequireAuthorization(Policies.Admin).WithSummary("Create a zone with location and quiet hours");

        var zonesById = api.MapGroup("/zones").WithTags("Facilities and zones").RequireAuthorization();

        zonesById.MapGet("/{id:guid}", async (Guid id, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            var visible = db.VisibleFacilityIds(cu);
            var z = await db.Zones.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == id && x.DeletedAt == null && visible.Contains(x.FacilityId), ct);
            return z is null ? ApiError.NotFound("Zone").ToResult() : Results.Ok(ToZoneDto(z));
        }).WithSummary("Get a zone");

        zonesById.MapPut("/{id:guid}", async (Guid id, ZoneRequest req, AquawiseDbContext db,
            Monitoring.MonitoringConfigCache monitoring, CancellationToken ct) =>
        {
            var z = await db.Zones.SingleOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct);
            if (z is null) return ApiError.NotFound("Zone").ToResult();
            var (v, start, end) = ValidateZone(req);
            if (!v.IsValid) return v.ToError().ToResult();
            ApplyZone(z, req, start, end);
            await db.SaveChangesAsync(ct);
            monitoring.Invalidate();   // quiet hours / daily limit feed the rules engine
            return Results.Ok(ToZoneDto(z));
        }).RequireAuthorization(Policies.Admin).WithSummary("Update a zone");
    }

    // ------------------------------------------------------------------ validation
    private static Validator ValidateFacility(FacilityRequest r)
    {
        var v = new Validator()
            .Require("code", r.Code, 20)
            .Require("name", r.Name, 120)
            .MaxLength("type", r.Type, 40);
        if (r.TimeZone is { } tz && !TimeZoneInfo.TryFindSystemTimeZoneById(tz, out _))
            v.Add("timeZone", "Unknown IANA time zone, e.g. Asia/Manila.");
        return v;
    }

    private static void ApplyFacility(Facility f, FacilityRequest r)
    {
        f.Code = r.Code.Trim().ToUpperInvariant();
        f.Name = r.Name.Trim();
        f.Type = string.IsNullOrWhiteSpace(r.Type) ? null : r.Type.Trim();
        f.Address = string.IsNullOrWhiteSpace(r.Address) ? null : r.Address.Trim();
        f.TimeZone = string.IsNullOrWhiteSpace(r.TimeZone) ? f.TimeZone : r.TimeZone.Trim();
        if (r.Status is { } s) f.Status = s;
    }

    internal static (Validator, TimeOnly?, TimeOnly?) ValidateZone(ZoneRequest r)
    {
        var v = new Validator().Require("code", r.Code, 20).Require("name", r.Name, 80);
        var start = ParseTime(v, "quietHoursStart", r.QuietHoursStart);
        var end = ParseTime(v, "quietHoursEnd", r.QuietHoursEnd);
        v.Check(start.HasValue == end.HasValue, "quietHoursEnd", "Set both quiet-hours times or neither.");
        v.Check(start is null || start != end, "quietHoursEnd", "Quiet hours cannot start and end at the same time.");
        v.Check(r.DailyLimitLiters is null or > 0, "dailyLimitLiters", "Must be greater than 0.");
        return (v, start, end);
    }

    internal static TimeOnly? ParseTime(Validator v, string field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (TimeOnly.TryParseExact(value.Trim(), ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var t)) return t;
        v.Add(field, "Use 24-hour HH:mm, e.g. 22:00.");
        return null;
    }

    private static void ApplyZone(Zone z, ZoneRequest r, TimeOnly? start, TimeOnly? end)
    {
        z.Code = r.Code.Trim().ToUpperInvariant();
        z.Name = r.Name.Trim();
        z.LocationDescription = string.IsNullOrWhiteSpace(r.LocationDescription) ? null : r.LocationDescription.Trim();
        z.QuietHoursStart = start;
        z.QuietHoursEnd = end;
        z.DailyLimitLiters = r.DailyLimitLiters;
        if (r.Status is { } s) z.Status = s;
    }
}
