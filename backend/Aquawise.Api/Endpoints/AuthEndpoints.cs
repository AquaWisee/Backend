using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

public sealed record LoginRequest(string Email, string Password);
public sealed record RefreshRequest(string RefreshToken);
public sealed record LogoutRequest(string? RefreshToken, string? DeviceToken);
public sealed record UpdateMeRequest(string FirstName, string LastName, string? Phone);
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

public sealed record TokenResponse(string AccessToken, DateTimeOffset AccessTokenExpiresAt,
                                   string RefreshToken, DateTimeOffset RefreshTokenExpiresAt, MeDto User);

public sealed record MeDto(Guid Id, string? EmployeeNo, string FirstName, string LastName, string FullName,
                           string Email, string? Phone, UserRole Role, Guid[] FacilityIds);

/// <summary>PRD §6.4 Auth: POST /auth/login, /auth/refresh, /auth/logout, GET|PUT /me, PUT /me/password.</summary>
public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth").WithTags("Auth").AllowAnonymous();

        auth.MapPost("/login", async (LoginRequest req, AuthService svc, AquawiseDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrEmpty(req.Password))
                return ApiError.Validation("email", "Email and password are required.").ToResult();

            var result = await svc.LoginAsync(Users.NormalizeEmail(req.Email), req.Password, ct);
            return result.Ok ? Results.Ok(await ToResponse(result.Value!, db, ct)) : result.Error!.ToResult();
        }).RequireRateLimiting(RateLimits.Login)
          .WithSummary("Sign in with email and password");

        auth.MapPost("/refresh", async (RefreshRequest req, AuthService svc, AquawiseDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.RefreshToken))
                return ApiError.Validation("refreshToken", "Required.").ToResult();
            var result = await svc.RefreshAsync(req.RefreshToken, ct);
            return result.Ok ? Results.Ok(await ToResponse(result.Value!, db, ct)) : result.Error!.ToResult();
        }).WithSummary("Exchange a refresh token for new tokens (the old refresh token stops working)");

        auth.MapPost("/logout", async (LogoutRequest req, AuthService svc, AquawiseDbContext db, CancellationToken ct) =>
        {
            if (!string.IsNullOrWhiteSpace(req.RefreshToken)) await svc.LogoutAsync(req.RefreshToken, ct);
            // Stop pushing to this phone. The token alone identifies it; no login needed to drop it.
            if (!string.IsNullOrWhiteSpace(req.DeviceToken))
                await db.DeviceTokens.Where(t => t.Token == req.DeviceToken).ExecuteDeleteAsync(ct);
            return Results.NoContent();
        }).WithSummary("Revoke a refresh token and forget this device's FCM token");

        var me = api.MapGroup("/me").WithTags("Auth").RequireAuthorization();

        me.MapGet("/", async (ICurrentUser cu, AquawiseDbContext db, CancellationToken ct) =>
        {
            var user = await LoadMe(db, cu.UserId!.Value, ct);
            return user is null ? ApiError.NotFound("User").ToResult() : Results.Ok(user);
        }).WithSummary("The signed-in user");

        me.MapPut("/", async (UpdateMeRequest req, ICurrentUser cu, AquawiseDbContext db, CancellationToken ct) =>
        {
            var v = new Validator()
                .Require("firstName", req.FirstName, 80)
                .Require("lastName", req.LastName, 80)
                .MaxLength("phone", req.Phone, 20);
            if (!v.IsValid) return v.ToError().ToResult();

            var user = await db.Users.SingleOrDefaultAsync(u => u.Id == cu.UserId, ct);
            if (user is null) return ApiError.NotFound("User").ToResult();
            user.FirstName = req.FirstName.Trim();
            user.LastName = req.LastName.Trim();
            user.Phone = string.IsNullOrWhiteSpace(req.Phone) ? null : req.Phone.Trim();
            await db.SaveChangesAsync(ct);
            return Results.Ok(await LoadMe(db, user.Id, ct));
        }).WithSummary("Update own profile (FR-7.12, FR-11.7)");

        me.MapPut("/password", async (ChangePasswordRequest req, ICurrentUser cu, AquawiseDbContext db,
            IPasswordHasher<User> hasher, AuthService svc, CancellationToken ct) =>
        {
            if (AuthService.ValidatePassword(req.NewPassword) is { } msg)
                return ApiError.Validation("newPassword", msg).ToResult();

            var user = await db.Users.SingleOrDefaultAsync(u => u.Id == cu.UserId, ct);
            if (user is null) return ApiError.NotFound("User").ToResult();
            if (hasher.VerifyHashedPassword(user, user.PasswordHash, req.CurrentPassword ?? "") ==
                PasswordVerificationResult.Failed)
                return ApiError.BadRequest("WRONG_PASSWORD", "Current password is incorrect.").ToResult();

            user.PasswordHash = hasher.HashPassword(user, req.NewPassword);
            await db.SaveChangesAsync(ct);
            await svc.RevokeAllAsync(user.Id, ct);   // other devices must sign in again
            return Results.NoContent();
        }).WithSummary("Change own password; signs out every other session");
    }

    private static async Task<TokenResponse> ToResponse(IssuedTokens t, AquawiseDbContext db, CancellationToken ct)
    {
        var me = await LoadMe(db, t.UserId, ct);
        return new TokenResponse(t.AccessToken, t.AccessTokenExpiresAt, t.RefreshToken, t.RefreshTokenExpiresAt, me!);
    }

    private static Task<MeDto?> LoadMe(AquawiseDbContext db, Guid id, CancellationToken ct) =>
        db.Users.AsNoTracking().Where(u => u.Id == id)
            .Select(u => new MeDto(u.Id, u.EmployeeNo, u.FirstName, u.LastName, u.FirstName + " " + u.LastName,
                u.Email, u.Phone, u.Role, u.Facilities.Select(f => f.FacilityId).ToArray()))
            .SingleOrDefaultAsync(ct);
}
