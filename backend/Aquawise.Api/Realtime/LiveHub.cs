using System.Security.Claims;
using Aquawise.Api.Auth;
using Aquawise.Api.Data;
using Aquawise.Api.Endpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Realtime;

/// <summary>
/// /hubs/live (PRD §6.5, contract §7). Server → client only. On connect the
/// connection joins:
/// <list type="bullet">
/// <item><c>user:{id}</c> for everyone (notifications, work orders assigned to them)</item>
/// <item><c>facility:{id}</c> for each visible facility, web roles only. Technicians see
/// only their assigned zones (permission matrix), so they get no facility-wide stream.</item>
/// </list>
/// </summary>
[Authorize]
public sealed class LiveHub(AquawiseDbContext db) : Hub
{
    public static string FacilityGroup(Guid facilityId) => $"facility:{facilityId}";
    public static string UserGroup(Guid userId) => $"user:{userId}";

    public override async Task OnConnectedAsync()
    {
        var user = new PrincipalUser(Context.User);
        if (user.UserId is not { } userId)
        {
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId));
        if (user.Role is RoleNames.Admin or RoleNames.FacilityManager or RoleNames.Supervisor)
        {
            var facilities = await db.VisibleFacilityIds(user).ToListAsync(Context.ConnectionAborted);
            foreach (var f in facilities)
                await Groups.AddToGroupAsync(Context.ConnectionId, FacilityGroup(f));
        }
        await base.OnConnectedAsync();
    }

    /// <summary>The caller from the connection's claims (hubs have no per-call HttpContext).</summary>
    private sealed class PrincipalUser(ClaimsPrincipal? principal) : ICurrentUser
    {
        public Guid? UserId => Guid.TryParse(principal?.FindFirstValue(AuthClaims.Subject), out var id) ? id : null;
        public string? Role => principal?.FindFirstValue(AuthClaims.Role);
        public string? IpAddress => null;
        public bool IsAdmin => Role == RoleNames.Admin;
    }
}
