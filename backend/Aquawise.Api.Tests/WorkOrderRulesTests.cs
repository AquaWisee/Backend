using Aquawise.Api.Data;
using Aquawise.Api.WorkOrders;
using static Aquawise.Api.WorkOrders.WorkOrderAction;

namespace Aquawise.Api.Tests;

public class WorkOrderRulesTests
{
    [Theory]
    [InlineData(WorkOrderStatus.Reported, new[] { Assign, Cancel })]
    [InlineData(WorkOrderStatus.Assigned, new[] { Assign, Cancel })]
    [InlineData(WorkOrderStatus.Inspecting, new[] { Assign, Cancel })]
    [InlineData(WorkOrderStatus.ForVerification, new[] { Assign, Verify, Return, Cancel })]
    [InlineData(WorkOrderStatus.Completed, new WorkOrderAction[0])]
    [InlineData(WorkOrderStatus.Cancelled, new WorkOrderAction[0])]
    public void Supervisor_actions(WorkOrderStatus status, WorkOrderAction[] expected) =>
        Assert.Equal(expected, WorkOrderRules.Allowed(status, RoleNames.Supervisor, isAssignee: false));

    [Theory]
    [InlineData(WorkOrderStatus.Reported, new WorkOrderAction[0])]
    [InlineData(WorkOrderStatus.Assigned, new[] { StartInspection })]
    [InlineData(WorkOrderStatus.Inspecting, new[] { StartRepair, AddUpdate, Submit })]   // submit without repair
    [InlineData(WorkOrderStatus.Repairing, new[] { AddUpdate, Submit })]
    [InlineData(WorkOrderStatus.ForVerification, new WorkOrderAction[0])]
    [InlineData(WorkOrderStatus.Completed, new WorkOrderAction[0])]
    public void Assigned_technician_actions(WorkOrderStatus status, WorkOrderAction[] expected) =>
        Assert.Equal(expected, WorkOrderRules.Allowed(status, RoleNames.Technician, isAssignee: true));

    [Theory]
    [InlineData(RoleNames.Technician, false)]   // someone else's order
    [InlineData(RoleNames.FacilityManager, false)]
    [InlineData(RoleNames.Admin, false)]
    public void Others_get_no_buttons(string role, bool assignee) =>
        Assert.Empty(WorkOrderRules.Allowed(WorkOrderStatus.Inspecting, role, assignee));

    [Theory]
    [InlineData(StartInspection, WorkOrderStatus.Inspecting)]
    [InlineData(StartRepair, WorkOrderStatus.Repairing)]
    [InlineData(Submit, WorkOrderStatus.ForVerification)]
    [InlineData(Verify, WorkOrderStatus.Completed)]
    [InlineData(Return, WorkOrderStatus.Assigned)]
    [InlineData(Assign, WorkOrderStatus.Assigned)]
    [InlineData(Cancel, WorkOrderStatus.Cancelled)]
    [InlineData(AddUpdate, WorkOrderStatus.Repairing)]
    public void Next_status(WorkOrderAction action, WorkOrderStatus expected) =>
        Assert.Equal(expected, WorkOrderRules.Next(action, WorkOrderStatus.Repairing));

    [Theory]
    [InlineData(AlertType.ContinuousFlow, WorkOrderType.LeakInspection)]
    [InlineData(AlertType.WaterDetected, WorkOrderType.LeakInspection)]
    [InlineData(AlertType.CriticalTank, WorkOrderType.TankIssue)]
    [InlineData(AlertType.PumpLongRun, WorkOrderType.PumpIssue)]
    [InlineData(AlertType.DeviceOffline, WorkOrderType.SensorIssue)]
    public void Work_order_type_from_alert(AlertType alert, WorkOrderType expected) =>
        Assert.Equal(expected, WorkOrderRules.TypeFor(alert));

    [Fact]
    public void Photo_type_comes_from_the_bytes_not_the_name()
    {
        Assert.Equal("image/jpeg", WorkOrderRules.PhotoMime([0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10]));
        Assert.Equal("image/png", WorkOrderRules.PhotoMime([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]));
        Assert.Null(WorkOrderRules.PhotoMime("GIF89a"u8));
        Assert.Null(WorkOrderRules.PhotoMime("%PDF-1.7"u8));
        Assert.Null(WorkOrderRules.PhotoMime([0xFF, 0xD8]));   // truncated
        Assert.Null(WorkOrderRules.PhotoMime([]));
    }
}
