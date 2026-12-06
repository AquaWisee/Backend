using Aquawise.Api.Data;
using Aquawise.Api.Notifications;
using Microsoft.AspNetCore.SignalR;

namespace Aquawise.Api.Realtime;

/// <summary>SignalR event names (contract §7). The clients listen for exactly these strings.</summary>
public static class LiveEventNames
{
    public const string ReadingReceived = "reading.received";
    public const string ZoneFlowChanged = "zone.flowChanged";
    public const string TankLevelChanged = "tank.levelChanged";
    public const string PumpStatusChanged = "pump.statusChanged";
    public const string DeviceStatusChanged = "device.statusChanged";
    public const string AlertRaised = "alert.raised";
    public const string AlertUpdated = "alert.updated";
    public const string AlertClosed = "alert.closed";
    public const string WorkOrderCreated = "workOrder.created";
    public const string WorkOrderStatusChanged = "workOrder.statusChanged";
    public const string WorkOrderAssigned = "workOrder.assigned";
    public const string WorkOrderReturned = "workOrder.returned";
    public const string NotificationCreated = "notification.created";
}

public sealed record ZoneFlowChanged(Guid ZoneId, Guid FacilityId, decimal FlowLpm, decimal TodayLiters,
    DateTimeOffset DeviceTs);

public sealed record TankLevelChanged(Guid EquipmentId, Guid FacilityId, decimal LevelPct, decimal? VolumeLiters,
    TankState State, DateTimeOffset DeviceTs);

public sealed record PumpStatusChanged(Guid EquipmentId, Guid FacilityId, PumpStatus Status, decimal Amps,
    DateTimeOffset At);

public sealed record DeviceStatusChanged(Guid DeviceId, string DeviceCode, Guid FacilityId, DeviceStatus Status,
    DeviceStatus FromStatus, DateTimeOffset? LastSeenAt);

/// <summary>
/// Collects live events during a unit of work and sends them only after it commits
/// (<see cref="FlushAsync"/>), so a client never sees a reading or alert that was rolled
/// back. Scoped: one buffer per MQTT message, sweep tick or HTTP request. FCM pushes
/// wait in the same buffer for the same reason.
/// </summary>
public sealed class LiveEvents(IHubContext<LiveHub> hub, PushQueue pushes, ILogger<LiveEvents> logger)
{
    private readonly List<(string Group, string Name, object Payload)> _pending = [];
    private readonly List<Guid> _pushes = [];

    public void ToFacility(Guid facilityId, string name, object payload) =>
        _pending.Add((LiveHub.FacilityGroup(facilityId), name, payload));

    public void ToUser(Guid userId, string name, object payload) =>
        _pending.Add((LiveHub.UserGroup(userId), name, payload));

    /// <summary>Queues an FCM push of a saved notification (sent after commit).</summary>
    public void Push(Guid notificationId) => _pushes.Add(notificationId);

    public void Clear()
    {
        _pending.Clear();
        _pushes.Clear();
    }

    public async Task FlushAsync()
    {
        foreach (var id in _pushes) pushes.Enqueue(id);
        _pushes.Clear();
        if (_pending.Count == 0) return;
        var batch = _pending.ToArray();
        _pending.Clear();
        foreach (var (group, name, payload) in batch)
        {
            try
            {
                await hub.Clients.Group(group).SendAsync(name, payload);
            }
            catch (Exception ex)
            {
                // Live updates are best effort: the data is committed and clients reload on reconnect.
                logger.LogWarning(ex, "Sending {Event} to {Group} failed", name, group);
            }
        }
    }
}
