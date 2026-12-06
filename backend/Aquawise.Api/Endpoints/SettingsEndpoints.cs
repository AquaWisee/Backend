using System.Text.Json;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

public sealed record SettingDto(string Key, JsonElement Value, string? Description, DateTimeOffset UpdatedAt);

public sealed record UpdateSettingRequest(JsonElement? Value);

public sealed record AuditLogDto(long Id, UserRef? Actor, string Action, string EntityType, string? EntityId,
    JsonElement? Before, JsonElement? After, string? IpAddress, DateTimeOffset CreatedAt);

/// <summary>FR-11.8: Admin edits system settings and reads the audit log of configuration changes.</summary>
public static class SettingsEndpoints
{
    // Settings with a hard range; others only need to keep their shape and stay >= 0.
    private static readonly Dictionary<string, (decimal Min, decimal Max)> Ranges = new()
    {
        ["telemetry_interval_s"] = (5, 60),
        ["heartbeat_interval_s"] = (5, 300),
        ["offline_missed_heartbeats"] = (1, 10),
        ["channel_stale_after_s"] = (10, 3600),
        ["rule_sweep_interval_s"] = (5, 300),
        ["default_k_factor"] = (1, 10000),
        ["verification_window_min"] = (1, 240),
        ["photo_max_per_update"] = (1, 5),
        ["photo_max_bytes"] = (100_000, 5_242_880),
        ["accuracy_pass_pct"] = (0.1m, 50),
        ["tank_accuracy_pass_cm"] = (0.1m, 50),
        ["reading_retention_days"] = (7, 3650),
        ["heartbeat_retention_days"] = (1, 365),
        ["ai_summary_daily_limit"] = (0, 200),
        ["signed_url_ttl_s"] = (60, 86400),
    };

    public static void MapSettingsEndpoints(this RouteGroupBuilder api)
    {
        var settingsGroup = api.MapGroup("/settings").WithTags("Settings").RequireAuthorization(Policies.Admin);

        settingsGroup.MapGet("/", async (AquawiseDbContext db, CancellationToken ct) =>
        {
            var rows = await db.SystemSettings.AsNoTracking().OrderBy(s => s.Key).ToListAsync(ct);
            return Results.Ok(rows.Select(ToDto).ToList());
        }).WithSummary("All system settings (PRD §4.1 business rules)");

        settingsGroup.MapPut("/{key}", async (string key, UpdateSettingRequest req, AquawiseDbContext db,
            SettingsService settings, CancellationToken ct) =>
        {
            var row = await db.SystemSettings.SingleOrDefaultAsync(s => s.Key == key, ct);
            if (row is null) return ApiError.NotFound("Setting").ToResult();
            if (req.Value is not { } value) return ApiError.Validation("value", "Required.").ToResult();

            using var current = JsonDocument.Parse(row.Value);
            if (Validate(key, current.RootElement, value) is { } error)
                return ApiError.Validation("value", error).ToResult();

            row.Value = value.GetRawText();
            await db.SaveChangesAsync(ct);   // SystemSetting is IAudited: before/after go to audit_log
            settings.Invalidate();
            return Results.Ok(ToDto(row));
        }).WithSummary("Change one setting (same shape as before; ranges checked)");

        api.MapGet("/audit-log", async ([AsParameters] ListQuery q, string? entityType, string? entityId,
            Guid? actorUserId, DateTimeOffset? from, DateTimeOffset? to, AquawiseDbContext db, CancellationToken ct) =>
        {
            var query = db.AuditLog.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(entityType)) query = query.Where(a => a.EntityType == entityType);
            if (!string.IsNullOrWhiteSpace(entityId)) query = query.Where(a => a.EntityId == entityId);
            if (actorUserId is not null) query = query.Where(a => a.ActorUserId == actorUserId);
            if (from is not null) query = query.Where(a => a.CreatedAt >= from);
            if (to is not null) query = query.Where(a => a.CreatedAt < to);
            if (q.Search is { } s) query = query.Where(a => a.Action.Contains(s.ToUpper()));

            var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(a => a.Id)
                .Skip((q.SafePage - 1) * q.SafePageSize).Take(q.SafePageSize).ToListAsync(ct);
            var actorIds = rows.Select(r => r.ActorUserId).OfType<Guid>().Distinct().ToList();
            var actors = await db.Users.AsNoTracking().Where(u => actorIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => new UserRef(u.Id, u.FullName), ct);

            var items = rows.Select(r => new AuditLogDto(r.Id,
                r.ActorUserId is { } a && actors.TryGetValue(a, out var actor) ? actor : null,
                r.Action, r.EntityType, r.EntityId, Json(r.Before), Json(r.After), r.IpAddress, r.CreatedAt)).ToList();
            return Results.Ok(new Paged<AuditLogDto>(items, q.SafePage, q.SafePageSize, total));
        }).WithTags("Settings").RequireAuthorization(Policies.Admin)
          .WithSummary("Configuration changes, newest first: who, when, before and after (NFR-12)");
    }

    /// <summary>Null when the new value is acceptable for the setting.</summary>
    public static string? Validate(string key, JsonElement current, JsonElement value)
    {
        if (current.ValueKind == JsonValueKind.Number)
        {
            if (value.ValueKind != JsonValueKind.Number) return "Must be a number.";
            var n = value.GetDecimal();
            if (Ranges.TryGetValue(key, out var r))
                return n >= r.Min && n <= r.Max ? null : $"Must be between {r.Min} and {r.Max}.";
            return n >= 0 ? null : "Must not be negative.";
        }
        if (current.ValueKind == JsonValueKind.Object)
        {
            if (value.ValueKind != JsonValueKind.Object) return "Must be an object with the same fields.";
            var expected = current.EnumerateObject().Select(p => p.Name).Order().ToList();
            var given = value.EnumerateObject().Select(p => p.Name).Order().ToList();
            if (!expected.SequenceEqual(given)) return $"Fields must be: {string.Join(", ", expected)}.";
            if (value.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.Number || p.Value.GetDecimal() < 0))
                return "Every field must be a number, not negative.";
            if (value.TryGetProperty("min", out var min) && value.TryGetProperty("max", out var max)
                && min.GetDecimal() >= max.GetDecimal())
                return "min must be less than max.";
            return null;
        }
        return value.ValueKind == current.ValueKind ? null : $"Must be {current.ValueKind.ToString().ToLowerInvariant()}.";
    }

    private static SettingDto ToDto(SystemSetting s) =>
        new(s.Key, JsonDocument.Parse(s.Value).RootElement.Clone(), s.Description, s.UpdatedAt);

    private static JsonElement? Json(string? raw) => raw is null ? null : JsonDocument.Parse(raw).RootElement.Clone();
}
