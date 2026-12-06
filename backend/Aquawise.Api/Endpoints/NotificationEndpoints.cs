using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

public sealed record NotificationList(IReadOnlyList<NotificationDto> Items, int Page, int PageSize, int Total,
    int UnreadCount);

public sealed record RegisterDeviceTokenRequest(string? Token, DevicePlatform? Platform);

/// <summary>Contract §6: the bell list, read marks and FCM token registration. Every user sees only their own.</summary>
public static class NotificationEndpoints
{
    public static void MapNotificationEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/notifications").WithTags("Notifications").RequireAuthorization();

        g.MapGet("/", async ([AsParameters] ListQuery q, bool? unread, AquawiseDbContext db, ICurrentUser cu,
            CancellationToken ct) =>
        {
            var mine = db.Notifications.AsNoTracking().Where(n => n.RecipientUserId == cu.UserId);
            var unreadCount = await mine.CountAsync(n => n.ReadAt == null, ct);
            var query = unread == true ? mine.Where(n => n.ReadAt == null) : mine;
            var page = await query.OrderByDescending(n => n.CreatedAt).ToPagedAsync(q,
                n => new NotificationDto(n.Id, n.Type, n.Title, n.Body, n.WorkOrderId, n.AlertId, n.CreatedAt, n.ReadAt), ct);
            return Results.Ok(new NotificationList(page.Items, page.Page, page.PageSize, page.Total, unreadCount));
        }).WithSummary("My notifications, newest first, with the unread count for the bell badge");

        g.MapPost("/{id:guid}/read", async (Guid id, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            var n = await db.Notifications.SingleOrDefaultAsync(x => x.Id == id && x.RecipientUserId == cu.UserId, ct);
            if (n is null) return ApiError.NotFound("Notification").ToResult();
            n.ReadAt ??= DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).WithSummary("Mark one notification read");

        g.MapPost("/read-all", async (AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            await db.Notifications.Where(n => n.RecipientUserId == cu.UserId && n.ReadAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, DateTimeOffset.UtcNow), ct);
            return Results.NoContent();
        }).WithSummary("Mark all my notifications read");

        api.MapPost("/device-tokens", async (RegisterDeviceTokenRequest req, AquawiseDbContext db, ICurrentUser cu,
            CancellationToken ct) =>
        {
            var v = new Validator().Require("token", req.Token, 4096)
                .Check(req.Platform is not null, "platform", ApiEnum.Allowed<DevicePlatform>());
            if (!v.IsValid) return v.ToError().ToResult();

            // A token belongs to one install: if another account signed in on this phone before, it moves to this one.
            var token = req.Token!.Trim();
            var row = await db.DeviceTokens.SingleOrDefaultAsync(t => t.Token == token, ct);
            if (row is null)
                db.DeviceTokens.Add(row = new DeviceToken { Id = Guid.CreateVersion7(), Token = token });
            row.UserId = cu.UserId!.Value;
            row.Platform = req.Platform!.Value;
            row.LastSeenAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).WithTags("Notifications").RequireAuthorization()
          .WithSummary("Register this device's FCM token (after login and whenever FCM rotates it)");
    }
}
