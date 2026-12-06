using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Aquawise.Api.Common;

/// <summary>
/// Declares JWT bearer auth in the OpenAPI document so Scalar shows an
/// "Authentication" box: paste the accessToken from POST /api/auth/login.
/// </summary>
internal sealed class BearerSecurityTransformer : IOpenApiDocumentTransformer
{
    public const string SchemeName = "Bearer";

    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        document.Info.Title = "AQUAWISE API";
        document.Info.Description =
            "IoT water monitoring, leak detection and maintenance. Sign in with POST /api/auth/login, " +
            "then use the accessToken as a Bearer token. Errors are RFC 7807 problem details with a stable `code`.";

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes[SchemeName] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            Description = "Access token from POST /api/auth/login (valid 15 minutes).",
        };

        document.Security ??= [];
        document.Security.Add(new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference(SchemeName, document)] = [],
        });
        return Task.CompletedTask;
    }
}

public static class RateLimits
{
    public const string Login = "login";
    /// <summary>Photo uploads, per user.</summary>
    public const string Uploads = "uploads";
    /// <summary>Report and AI summary generation, per user.</summary>
    public const string Heavy = "heavy";
}
