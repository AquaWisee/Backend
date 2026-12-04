using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Auth;

/// <summary>Sign-in, refresh-token rotation and sign-out (FR-11.1, NFR-8).</summary>
public sealed class AuthService(AquawiseDbContext db, TokenService tokens, IPasswordHasher<User> hasher,
                                ILogger<AuthService> logger)
{
    public const int MinPasswordLength = 8;

    public async Task<Result<IssuedTokens>> LoginAsync(string email, string password, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(
            u => u.Email == email.Trim() && u.DeletedAt == null, ct);

        // Same error for unknown email and wrong password, so accounts can't be probed.
        if (user is null)
        {
            hasher.HashPassword(new User(), password);   // similar timing to a real check
            return ApiError.Unauthorized("INVALID_CREDENTIALS", "Email or password is incorrect.");
        }

        var check = hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (check == PasswordVerificationResult.Failed)
            return ApiError.Unauthorized("INVALID_CREDENTIALS", "Email or password is incorrect.");

        if (!user.CanSignIn)   // US-19: deactivated users cannot sign in
            return ApiError.Forbidden("ACCOUNT_INACTIVE", "This account is deactivated.");

        if (check == PasswordVerificationResult.SuccessRehashNeeded)
            user.PasswordHash = hasher.HashPassword(user, password);

        user.LastLoginAt = DateTimeOffset.UtcNow;
        var issued = Issue(user, replaces: null);
        await db.SaveChangesAsync(ct);
        return issued;
    }

    public async Task<Result<IssuedTokens>> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        var hash = TokenService.Hash(refreshToken);
        var stored = await db.RefreshTokens.Include(t => t.User)
            .SingleOrDefaultAsync(t => t.TokenHash == hash, ct);

        if (stored is null)
            return ApiError.Unauthorized("INVALID_REFRESH_TOKEN", "Sign in again.");

        if (stored.RevokedAt is not null)
        {
            // A rotated token was used again: it was copied. Revoke every session of this user.
            logger.LogWarning("Refresh token reuse for user {UserId}; revoking all sessions", stored.UserId);
            await RevokeAllAsync(stored.UserId, ct);
            return ApiError.Unauthorized("INVALID_REFRESH_TOKEN", "Sign in again.");
        }

        if (stored.ExpiresAt <= DateTimeOffset.UtcNow || !stored.User.CanSignIn)
            return ApiError.Unauthorized("INVALID_REFRESH_TOKEN", "Sign in again.");

        var issued = Issue(stored.User, replaces: stored);
        await db.SaveChangesAsync(ct);
        return issued;
    }

    public async Task LogoutAsync(string refreshToken, CancellationToken ct)
    {
        var hash = TokenService.Hash(refreshToken);
        await db.RefreshTokens
            .Where(t => t.TokenHash == hash && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow), ct);
    }

    public Task RevokeAllAsync(Guid userId, CancellationToken ct) =>
        db.RefreshTokens
            .Where(t => t.UserId == userId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow), ct);

    public static string? ValidatePassword(string? password) =>
        string.IsNullOrEmpty(password) || password.Length < MinPasswordLength
            ? $"Password must be at least {MinPasswordLength} characters."
            : null;

    private IssuedTokens Issue(User user, RefreshToken? replaces)
    {
        var (access, accessExpires) = tokens.CreateAccessToken(user);
        var (refresh, refreshHash, refreshExpires) = tokens.CreateRefreshToken();

        var row = new RefreshToken
        {
            Id = Guid.CreateVersion7(),
            UserId = user.Id,
            TokenHash = refreshHash,
            ExpiresAt = refreshExpires,
        };
        db.RefreshTokens.Add(row);

        if (replaces is not null)
        {
            replaces.RevokedAt = DateTimeOffset.UtcNow;
            replaces.ReplacedById = row.Id;
        }
        return new IssuedTokens(user.Id, access, accessExpires, refresh, refreshExpires);
    }
}
