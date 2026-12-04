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
}
