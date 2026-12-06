using System.Linq.Expressions;
using Aquawise.Api.Alerts;
using Aquawise.Api.Data;
using Aquawise.Api.Endpoints;

namespace Aquawise.Api.WorkOrders;

/// <summary>Contract §5.2: board cards, My Work Orders, history lists, live events.</summary>
public sealed record WorkOrderSummary(Guid Id, string WoNo, WorkOrderType Type, string Title,
    WorkOrderPriority Priority, WorkOrderStatus Status, ZoneRef? Zone, EquipmentRef? Equipment, AlertRef? Alert,
    UserRef? AssignedTo, DateOnly? TargetDate, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>Contract §5.3: the summary fields plus detail, updates, timeline and allowedActions.</summary>
public sealed record WorkOrderDto(Guid Id, string WoNo, WorkOrderType Type, string Title,
    WorkOrderPriority Priority, WorkOrderStatus Status, ZoneRef? Zone, EquipmentRef? Equipment, AlertRef? Alert,
    UserRef? AssignedTo, DateOnly? TargetDate, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    string? Instructions, UserRef CreatedBy, DateTimeOffset? AssignedAt, DateTimeOffset? SubmittedAt,
    UserRef? VerifiedBy, DateTimeOffset? VerifiedAt, DateTimeOffset? ClosedAt, string? CancelReason,
    WorkOrderUpdateDto? LatestUpdate, IReadOnlyList<WorkOrderUpdateDto> Updates,
    IReadOnlyList<WorkOrderEventDto> Timeline, IReadOnlyList<WorkOrderAction> AllowedActions);

public sealed record WorkOrderUpdateDto(Guid Id, UserRef Technician, bool ProblemFound, string Finding,
    ZoneRef? ConfirmedZone, EquipmentRef? ConfirmedEquipment, string? ConfirmedLocationText, string? ActionTaken,
    IReadOnlyList<PhotoDto> Photos, DateTimeOffset CreatedAt);

/// <summary>url is signed and expires (signed_url_ttl_s): re-fetch the work order for fresh ones.</summary>
public sealed record PhotoDto(Guid Id, string Url, string MimeType, int SizeBytes);

public sealed record WorkOrderEventDto(long Id, WorkOrderEventType Type, WorkOrderStatus? FromStatus,
    WorkOrderStatus? ToStatus, UserRef Actor, string? Note, DateTimeOffset OccurredAt);

public sealed record WorkOrderStatusChanged(WorkOrderSummary WorkOrder, WorkOrderStatus? FromStatus);

public sealed record WorkOrderNoteEvent(WorkOrderSummary WorkOrder, string? Note);

/// <summary>FR-6.7 verification chart.</summary>
public sealed record VerificationReadings(FlowSeries Series, DateTimeOffset? AlertStartedAt,
    DateTimeOffset? SubmittedAt, DateTimeOffset? WindowEndsAt);

// ---------------------------------------------------------------- requests
public sealed record CreateWorkOrderRequest(WorkOrderType? Type, string? Title, WorkOrderPriority? Priority,
    Guid? ZoneId, Guid? EquipmentId, string? Instructions, DateOnly? TargetDate, Guid? TechnicianId);

public sealed record ChangeStatusRequest(WorkOrderStatus? Status, string? Note);

public sealed record AssignRequest(Guid? TechnicianId, string? Note);

public sealed record NoteRequest(string? Note);

public sealed record CancelRequest(string? Reason);

/// <summary>Supervisor edits an open work order. Omitted (null) fields stay as they are.</summary>
public sealed record UpdateWorkOrderRequest(string? Title, WorkOrderPriority? Priority, string? Instructions,
    DateOnly? TargetDate);

public static class WorkOrderProjections
{
    public static readonly Expression<Func<WorkOrder, WorkOrderSummary>> ToSummary = w => new WorkOrderSummary(
        w.Id, w.WoNo, w.Type, w.Title, w.Priority, w.Status,
        w.Zone == null ? null : new ZoneRef(w.Zone.Id, w.Zone.Code, w.Zone.Name, w.Zone.LocationDescription),
        w.Equipment == null ? null : new EquipmentRef(w.Equipment.Id, w.Equipment.Code, w.Equipment.Name, w.Equipment.Type),
        w.Alert == null ? null : new AlertRef(w.Alert.Id, w.Alert.AlertNo, w.Alert.Type, w.Alert.Severity, w.Alert.Status),
        w.AssignedToUser == null ? null
            : new UserRef(w.AssignedToUser.Id, w.AssignedToUser.FirstName + " " + w.AssignedToUser.LastName),
        w.TargetDate, w.CreatedAt, w.UpdatedAt);

    public static UserRef Ref(User u) => new(u.Id, u.FullName);
}
