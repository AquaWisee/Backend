using Aquawise.Api.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Auth;

public sealed class BootstrapOptions
{
    public string? AdminEmail { get; set; }
    public string? AdminPassword { get; set; }
}

/// <summary>
/// Creates the first ADMIN on startup when the database has no active admin, so
/// the system can be set up without touching SQL. The password is hashed with
/// ASP.NET Core Identity's PasswordHasher (NFR-8), which is why it isn't seeded in SQL.
/// </summary>
public static class AdminSeeder
{
    public static async Task SeedAsync(IServiceProvider services, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AquawiseDbContext>();
        var options = scope.ServiceProvider.GetRequiredService<BootstrapOptions>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("AdminSeeder");

        var hasAdmin = await db.Users.AnyAsync(
            u => u.Role == UserRole.Admin && u.Status == RecordStatus.Active && u.DeletedAt == null, ct);
        if (hasAdmin) return;

        if (string.IsNullOrWhiteSpace(options.AdminEmail) || string.IsNullOrWhiteSpace(options.AdminPassword))
        {
            logger.LogWarning("No active ADMIN exists. Set Bootstrap:AdminEmail and Bootstrap:AdminPassword " +
                              "(BOOTSTRAP_ADMIN_EMAIL / BOOTSTRAP_ADMIN_PASSWORD in .env) and restart.");
            return;
        }
        if (AuthService.ValidatePassword(options.AdminPassword) is { } error)
        {
            logger.LogError("Bootstrap admin not created: {Error}", error);
            return;
        }

        var admin = new User
        {
            Id = Guid.CreateVersion7(),
            FirstName = "System",
            LastName = "Administrator",
            Email = options.AdminEmail.Trim(),
            Role = UserRole.Admin,
        };
        admin.PasswordHash = hasher.HashPassword(admin, options.AdminPassword);
        db.Users.Add(admin);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Created bootstrap admin {Email}", admin.Email);
    }
}
