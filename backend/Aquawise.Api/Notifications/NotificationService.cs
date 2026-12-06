using System.Threading.Channels;
using Aquawise.Api.Data;
using Aquawise.Api.Realtime;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Notifications;

/// <summary>Notification types (contract §6). Clients switch on these strings.</summary>
public static class NotificationTypes
{
    public const string WorkOrderAssigned = "WORK_ORDER_ASSIGNED";
    public const string WorkOrderReturned = "WORK_ORDER_RETURNED";
    public const string WorkOrderHighPriority = "WORK_ORDER_HIGH_PRIORITY";
    public const string WorkOrderSubmitted = "WORK_ORDER_SUBMITTED";
    public const string WorkOrderCompleted = "WORK_ORDER_COMPLETED";
    public const string AlertRaised = "ALERT_RAISED";
}

public sealed record NotificationDto(Guid Id, string Type, string Title, string? Body, Guid? WorkOrderId,
    Guid? AlertId, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt)
{
    public static NotificationDto Of(Notification n) =>
        new(n.Id, n.Type, n.Title, n.Body, n.WorkOrderId, n.AlertId, n.CreatedAt, n.ReadAt);
}

/// <summary>Notification ids waiting for an FCM push. Filled after commit by <see cref="LiveEvents.FlushAsync"/>.</summary>
public sealed class PushQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>(new() { SingleReader = true });
    public ChannelReader<Guid> Reader => _channel.Reader;
    public void Enqueue(Guid notificationId) => _channel.Writer.TryWrite(notificationId);
}

/// <summary>
/// In-app notifications (bell list), the notification.created live event and the FCM push.
/// Adds rows to the caller's unit of work: nothing is sent until the caller saves, commits
/// and calls <see cref="LiveEvents.FlushAsync"/>.
/// </summary>
public sealed class NotificationService(AquawiseDbContext db, LiveEvents live)
{
    public void Notify(IEnumerable<Guid> recipients, string type, string title, string? body,
        Guid? workOrderId = null, Guid? alertId = null)
    {
        foreach (var userId in recipients.Distinct())
        {
            var n = new Notification
            {
                Id = Guid.CreateVersion7(),
                RecipientUserId = userId,
                Type = type,
                Title = title.Length > 150 ? title[..150] : title,
                Body = body,
                WorkOrderId = workOrderId,
                AlertId = alertId,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            db.Notifications.Add(n);
            live.ToUser(userId, LiveEventNames.NotificationCreated, NotificationDto.Of(n));
            live.Push(n.Id);
        }
    }

    /// <summary>Active users of a facility with one of the roles (e.g. its supervisors).</summary>
    public Task<List<Guid>> StaffAsync(Guid facilityId, IReadOnlyCollection<UserRole> roles, CancellationToken ct) =>
        db.Users.AsNoTracking()
            .Where(u => roles.Contains(u.Role) && u.Status == RecordStatus.Active && u.DeletedAt == null
                        && u.Facilities.Any(f => f.FacilityId == facilityId))
            .Select(u => u.Id)
            .ToListAsync(ct);
}
