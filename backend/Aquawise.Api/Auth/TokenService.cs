using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Aquawise.Api.Data;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Aquawise.Api.Auth;

public sealed class JwtOptions
{
    public string Issuer { get; set; } = "aquawise";
    public string Audience { get; set; } = "aquawise";
    /// <summary>HMAC key, at least 32 bytes. scripts/init-env.sh generates 48.</summary>
    public string SigningKey { get; set; } = "";
    public int AccessTokenMinutes { get; set; } = 15;   // NFR-8
    public int RefreshTokenDays { get; set; } = 7;      // NFR-8

    public SymmetricSecurityKey Key()
    {
        var bytes = Encoding.UTF8.GetBytes(SigningKey);
        if (bytes.Length < 32)
            throw new InvalidOperationException("Jwt:SigningKey must be at least 32 bytes (run scripts/init-env.sh).");
        return new SymmetricSecurityKey(bytes);
    }
}

public sealed record IssuedTokens(Guid UserId, string AccessToken, DateTimeOffset AccessTokenExpiresAt,
                                  string RefreshToken, DateTimeOffset RefreshTokenExpiresAt);

public sealed class TokenService(JwtOptions options)
{
    private readonly JsonWebTokenHandler _handler = new();
    private readonly SigningCredentials _credentials = new(options.Key(), SecurityAlgorithms.HmacSha256);

    public (string Token, DateTimeOffset ExpiresAt) CreateAccessToken(User user)
    {
        var now = DateTime.UtcNow;
        var expires = now.AddMinutes(options.AccessTokenMinutes);
        var token = _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = options.Issuer,
            Audience = options.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = expires,
            SigningCredentials = _credentials,
            Subject = new ClaimsIdentity(
            [
                new Claim(AuthClaims.Subject, user.Id.ToString()),
                new Claim(AuthClaims.Email, user.Email),
                new Claim(AuthClaims.Name, user.FullName),
                new Claim(AuthClaims.Role, RoleNames.Of(user.Role)),
            ]),
        });
        return (token, new DateTimeOffset(expires, TimeSpan.Zero));
    }

    /// <summary>A new opaque refresh token and the SHA-256 hash that is stored.</summary>
    public (string Token, string Hash, DateTimeOffset ExpiresAt) CreateRefreshToken()
    {
        var token = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        return (token, Hash(token), DateTimeOffset.UtcNow.AddDays(options.RefreshTokenDays));
    }

    public static string Hash(string refreshToken) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken)));

    public TokenValidationParameters ValidationParameters() => new()
    {
        ValidIssuer = options.Issuer,
        ValidAudience = options.Audience,
        IssuerSigningKey = options.Key(),
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = AuthClaims.Subject,
        RoleClaimType = AuthClaims.Role,
    };
}
