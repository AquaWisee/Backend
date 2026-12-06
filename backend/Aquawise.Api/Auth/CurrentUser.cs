using System.Security.Claims;
using Aquawise.Api.Data;

namespace Aquawise.Api.Auth;

/// <summary>The signed-in caller, or nobody (background services, anonymous endpoints).</summary>
public interface ICurrentUser
{
    Guid? UserId { get; }
    string? Role { get; }
    string? IpAddress { get; }
    bool IsAdmin { get; }
}

public sealed class HttpCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public Guid? UserId =>
        Guid.TryParse(Principal?.FindFirstValue(AuthClaims.Subject), out var id) ? id : null;

    public string? Role => Principal?.FindFirstValue(AuthClaims.Role);

    public string? IpAddress => accessor.HttpContext?.Connection.RemoteIpAddress?.ToString();

    public bool IsAdmin => Role == RoleNames.Admin;
}

public static class AuthClaims
{
    public const string Subject = "sub";
    public const string Role = "role";
    public const string Email = "email";
    public const string Name = "name";
}

public static class Policies
{
    public const string Admin = "admin";
    /// <summary>Web roles: Admin, Facility Manager, Supervisor (PRD §3.1).</summary>
    public const string WebStaff = "web-staff";
    /// <summary>Facility Manager only: monitoring thresholds (FR-11.6, US-05).</summary>
    public const string FacilityManager = "facility-manager";
    /// <summary>Supervisor only: create, assign, verify, return and cancel work orders (FR-6.x).</summary>
    public const string Supervisor = "supervisor";
    /// <summary>Technician only: their assigned work orders (F7).</summary>
    public const string Technician = "technician";
    /// <summary>Admin runs calibration and accuracy tests; the Facility Manager views them (FR-8.7).</summary>
    public const string CalibrationView = "calibration-view";
}
