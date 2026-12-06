using Aquawise.Api.Data;

namespace Aquawise.Api.WorkOrders;

/// <summary>The buttons a caller may press (contract §5.1). JSON: START_INSPECTION, ASSIGN…</summary>
public enum WorkOrderAction { StartInspection, StartRepair, AddUpdate, Submit, Assign, Verify, Return, Cancel }

/// <summary>
/// The work order state machine (FR-6.4, FR-6.9, contract §5.1) in one place. The same table
/// gives allowedActions to the apps and guards every action endpoint, so they can't disagree.
/// </summary>
public static class WorkOrderRules
{
    public static IReadOnlyList<WorkOrderAction> Allowed(WorkOrderStatus status, string? role, bool isAssignee)
    {
        var open = status is not (WorkOrderStatus.Completed or WorkOrderStatus.Cancelled);
        if (role == RoleNames.Supervisor)
        {
            var actions = new List<WorkOrderAction>();
            if (open) actions.Add(WorkOrderAction.Assign);   // assign, or reassign (FR-6.8)
            if (status == WorkOrderStatus.ForVerification)
                actions.AddRange([WorkOrderAction.Verify, WorkOrderAction.Return]);
            if (open) actions.Add(WorkOrderAction.Cancel);
            return actions;
        }
        if (role == RoleNames.Technician && isAssignee)
        {
            return status switch
            {
                WorkOrderStatus.Assigned => [WorkOrderAction.StartInspection],
                // Inspection can go straight to submit when no repair was needed.
                WorkOrderStatus.Inspecting => [WorkOrderAction.StartRepair, WorkOrderAction.AddUpdate, WorkOrderAction.Submit],
                WorkOrderStatus.Repairing => [WorkOrderAction.AddUpdate, WorkOrderAction.Submit],
                _ => [],
            };
        }
        return [];
    }

    /// <summary>Status after the action. AddUpdate keeps the current one.</summary>
    public static WorkOrderStatus Next(WorkOrderAction action, WorkOrderStatus current) => action switch
    {
        WorkOrderAction.StartInspection => WorkOrderStatus.Inspecting,
        WorkOrderAction.StartRepair => WorkOrderStatus.Repairing,
        WorkOrderAction.Submit => WorkOrderStatus.ForVerification,
        WorkOrderAction.Assign or WorkOrderAction.Return => WorkOrderStatus.Assigned,
        WorkOrderAction.Verify => WorkOrderStatus.Completed,
        WorkOrderAction.Cancel => WorkOrderStatus.Cancelled,
        _ => current,
    };

    /// <summary>Default work order type for "Create Work Order" on an alert.</summary>
    public static WorkOrderType TypeFor(AlertType alert) => alert switch
    {
        AlertType.LowTank or AlertType.CriticalTank => WorkOrderType.TankIssue,
        AlertType.PumpLongRun or AlertType.PumpShortCycling => WorkOrderType.PumpIssue,
        AlertType.DeviceOffline => WorkOrderType.SensorIssue,
        _ => WorkOrderType.LeakInspection,
    };

    public static WorkOrderPriority PriorityFor(AlertSeverity severity) => severity switch
    {
        AlertSeverity.High => WorkOrderPriority.High,
        AlertSeverity.Medium => WorkOrderPriority.Medium,
        _ => WorkOrderPriority.Low,
    };

    /// <summary>
    /// The photo's real type from its first bytes (FR-7.8), never from the client's
    /// Content-Type: "image/jpeg", "image/png", or null for anything else.
    /// </summary>
    public static string? PhotoMime(ReadOnlySpan<byte> head) =>
        head is [0xFF, 0xD8, 0xFF, ..] ? "image/jpeg"
        : head is [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] ? "image/png"
        : null;
}
