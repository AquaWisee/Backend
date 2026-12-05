using Aquawise.Api.Auth;
using Aquawise.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

/// <summary>
/// Admins see every facility; everyone else sees the facilities assigned to them
/// in user_facilities (PRD §7.3). Every read of facility-owned data goes through this.
/// </summary>
public static class FacilityAccess
{
    public static IQueryable<Guid> VisibleFacilityIds(this AquawiseDbContext db, ICurrentUser user) =>
        user.IsAdmin
            ? db.Facilities.Where(f => f.DeletedAt == null).Select(f => f.Id)
            : db.UserFacilities.Where(uf => uf.UserId == user.UserId).Select(uf => uf.FacilityId);

    public static Task<bool> CanSeeFacilityAsync(this AquawiseDbContext db, ICurrentUser user, Guid facilityId,
        CancellationToken ct) =>
        db.VisibleFacilityIds(user).AnyAsync(id => id == facilityId, ct);

    /// <summary>
    /// A zone whose readings the caller may see, or null (→ 404). Web roles: any zone of a
    /// visible facility. Technicians: only a zone they have an open work order in
    /// (permission matrix, "assigned zone only").
    /// </summary>
    public static async Task<Zone?> ReadableZoneAsync(this AquawiseDbContext db, ICurrentUser user, Guid zoneId,
        CancellationToken ct)
    {
        var visible = db.VisibleFacilityIds(user);
        var zone = await db.Zones.AsNoTracking()
            .SingleOrDefaultAsync(z => z.Id == zoneId && z.DeletedAt == null && visible.Contains(z.FacilityId), ct);
        if (zone is null) return null;
        return user.Role != RoleNames.Technician || await HasOpenWorkOrderAsync(db, user, zone.Id, null, ct) ? zone : null;
    }

    /// <summary>Same rule as <see cref="ReadableZoneAsync"/> for a piece of equipment (its zone, or a work order on it).</summary>
    public static async Task<Equipment?> ReadableEquipmentAsync(this AquawiseDbContext db, ICurrentUser user,
        Guid equipmentId, CancellationToken ct)
    {
        var visible = db.VisibleFacilityIds(user);
        var eq = await db.Equipment.AsNoTracking()
            .SingleOrDefaultAsync(e => e.Id == equipmentId && e.DeletedAt == null && visible.Contains(e.FacilityId), ct);
        if (eq is null) return null;
        return user.Role != RoleNames.Technician || await HasOpenWorkOrderAsync(db, user, eq.ZoneId, eq.Id, ct) ? eq : null;
    }

    private static async Task<bool> HasOpenWorkOrderAsync(AquawiseDbContext db, ICurrentUser user, Guid? zoneId,
        Guid? equipmentId, CancellationToken ct) =>
        user.UserId is { } me && await db.QuerySingleAsync("""
            SELECT EXISTS (
                SELECT 1 FROM work_orders
                WHERE assigned_to = @me AND status NOT IN ('COMPLETED','CANCELLED')
                  AND (zone_id = @zone::uuid OR equipment_id = @equipment::uuid))
            """, r => r.GetBoolean(0), ct, ("me", me), ("zone", zoneId), ("equipment", equipmentId));
}
