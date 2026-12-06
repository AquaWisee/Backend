using System.Linq.Expressions;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.WorkOrders;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

/// <summary>Contract §5 work orders (F6 web, F7 mobile) and FR-6.10 maintenance history.</summary>
public static class WorkOrderEndpoints
{
    private static readonly Dictionary<string, Expression<Func<WorkOrder, object?>>> SortKeys = new()
    {
        ["createdAt"] = w => w.CreatedAt,
        ["updatedAt"] = w => w.UpdatedAt,
        ["priority"] = w => w.Priority,
        ["status"] = w => w.Status,
        ["woNo"] = w => w.WoNo,
        ["targetDate"] = w => w.TargetDate,
    };

    public static void MapWorkOrderEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/work-orders").WithTags("Work orders").RequireAuthorization();

        // ---------------------------------------------------------------- read
        g.MapGet("/", async ([AsParameters] ListQuery q, Guid? facilityId, [FromQuery] string[]? status,
            string? priority, Guid? technicianId, Guid? zoneId, Guid? equipmentId, DateTimeOffset? from,
            DateTimeOffset? to, WorkOrderService svc, CancellationToken ct) =>
        {
            var statuses = new List<WorkOrderStatus>();
            foreach (var s in status ?? [])
            {
                if (!ApiEnum.TryParse<WorkOrderStatus>(s, out var st))
                    return ApiError.Validation("status", ApiEnum.Allowed<WorkOrderStatus>()).ToResult();
                if (st is { } value) statuses.Add(value);
            }
            if (!ApiEnum.TryParse<WorkOrderPriority>(priority, out var pri))
                return ApiError.Validation("priority", ApiEnum.Allowed<WorkOrderPriority>()).ToResult();

            var query = svc.Readable();
            if (facilityId is not null) query = query.Where(w => w.FacilityId == facilityId);
            if (statuses.Count > 0) query = query.Where(w => statuses.Contains(w.Status));
            if (pri is not null) query = query.Where(w => w.Priority == pri);
            if (technicianId is not null) query = query.Where(w => w.AssignedTo == technicianId);
            if (zoneId is not null) query = query.Where(w => w.ZoneId == zoneId);
            if (equipmentId is not null) query = query.Where(w => w.EquipmentId == equipmentId);
            if (from is { } f) query = query.Where(w => w.CreatedAt >= f.ToUniversalTime());
            if (to is { } t) query = query.Where(w => w.CreatedAt < t.ToUniversalTime());
            if (q.Search is { } search)
                query = query.Where(w => EF.Functions.ILike(w.Title, $"%{search}%") || EF.Functions.ILike(w.WoNo, $"%{search}%"));

            return Results.Ok(await q.ApplySort(query, SortKeys, "-createdAt")
                .ToPagedAsync(q, WorkOrderProjections.ToSummary, ct));
        }).RequireAuthorization(Policies.WebStaff)
          .WithSummary("Work order board (repeat status for several: ?status=ASSIGNED&status=INSPECTING)");

        g.MapGet("/mine", async (bool? includeClosed, WorkOrderService svc, CancellationToken ct) =>
        {
            var since = DateTimeOffset.UtcNow.AddDays(-30);
            var query = svc.Readable().Where(w => !WorkOrder.ClosedStatuses.Contains(w.Status)
                || (includeClosed == true && w.ClosedAt >= since));
            // FR-7.1: priority then date. Open orders first, HIGH first, then oldest.
            return Results.Ok(await query
                .OrderBy(w => WorkOrder.ClosedStatuses.Contains(w.Status))
                .ThenByDescending(w => w.Priority).ThenBy(w => w.CreatedAt)
                .Select(WorkOrderProjections.ToSummary).ToListAsync(ct));
        }).RequireAuthorization(Policies.Technician)
          .WithSummary("My work orders (technician): open ones, HIGH first, then oldest");

        g.MapGet("/{id:guid}", async (Guid id, WorkOrderService svc, CancellationToken ct) =>
            await svc.DetailAsync(id, ct) is { } wo ? Results.Ok(wo) : WorkOrderService.NotFound.ToResult())
          .WithSummary("Full work order with updates, photos (signed URLs), timeline and allowedActions");

        g.MapGet("/{id:guid}/verification-readings", async (Guid id, WorkOrderService svc, CancellationToken ct) =>
            ToResult(await svc.VerificationAsync(id, ct)))
          .RequireAuthorization(Policies.WebStaff)
          .WithSummary("FR-6.7 chart: zone flow from 2 h before the alert to the end of the verification window");

        // ---------------------------------------------------------------- supervisor
        g.MapPost("/", async (CreateWorkOrderRequest req, WorkOrderService svc, CancellationToken ct) =>
            Created(await svc.CreateAsync(req, null, ct)))
          .RequireAuthorization(Policies.Supervisor).WithSummary("Report a work order manually");

        api.MapPost("/alerts/{id:guid}/work-order", async (Guid id, CreateWorkOrderRequest? req, WorkOrderService svc,
            CancellationToken ct) =>
            Created(await svc.CreateAsync(req ?? new(null, null, null, null, null, null, null, null), id, ct)))
          .WithTags("Work orders").RequireAuthorization(Policies.Supervisor)
          .WithSummary("Create a work order from an alert (zone, equipment and priority copied from the alert)");

        g.MapPut("/{id:guid}", async (Guid id, UpdateWorkOrderRequest req, WorkOrderService svc, CancellationToken ct) =>
            ToResult(await svc.UpdateAsync(id, req, ct)))
          .RequireAuthorization(Policies.Supervisor)
          .WithSummary("Edit title, priority, instructions or target date of an open work order");

        g.MapPost("/{id:guid}/assign", async (Guid id, AssignRequest req, WorkOrderService svc, CancellationToken ct) =>
            ToResult(await svc.AssignAsync(id, req, ct)))
          .RequireAuthorization(Policies.Supervisor).WithSummary("Assign or reassign to an active technician");

        g.MapPost("/{id:guid}/verify", async (Guid id, NoteRequest req, WorkOrderService svc, CancellationToken ct) =>
            ToResult(await svc.VerifyAsync(id, req, ct)))
          .RequireAuthorization(Policies.Supervisor).WithSummary("Verify and close (resolves the linked alert)");

        g.MapPost("/{id:guid}/return", async (Guid id, NoteRequest req, WorkOrderService svc, CancellationToken ct) =>
            ToResult(await svc.ReturnAsync(id, req, ct)))
          .RequireAuthorization(Policies.Supervisor).WithSummary("Return to the technician (note required)");

        g.MapPost("/{id:guid}/cancel", async (Guid id, CancelRequest req, WorkOrderService svc, CancellationToken ct) =>
            ToResult(await svc.CancelAsync(id, req, ct)))
          .RequireAuthorization(Policies.Supervisor).WithSummary("Cancel (reason required; the alert goes back to the queue)");

        // ---------------------------------------------------------------- technician
        g.MapPost("/{id:guid}/status", async (Guid id, ChangeStatusRequest req, WorkOrderService svc, CancellationToken ct) =>
            ToResult(await svc.ChangeStatusAsync(id, req, ct)))
          .RequireAuthorization(Policies.Technician).WithSummary("Start inspection or repair");

        g.MapPost("/{id:guid}/updates", async (Guid id, HttpRequest http, WorkOrderService svc, CancellationToken ct) =>
        {
            var result = await svc.AddUpdateAsync(id, http, ct);
            return result.Ok
                ? Results.Created($"/api/work-orders/{id}", result.Value)
                : result.Error!.ToResult();
        }).RequireAuthorization(Policies.Technician)
          .WithMetadata(new RequestSizeLimitAttribute(26 * 1024 * 1024))   // 5 photos × 5 MB + text
          .RequireRateLimiting(RateLimits.Uploads)
          .WithSummary("Record findings with up to 5 photos (multipart/form-data, Idempotency-Key header)");

        g.MapPost("/{id:guid}/submit", async (Guid id, NoteRequest? req, WorkOrderService svc, CancellationToken ct) =>
            ToResult(await svc.SubmitAsync(id, req ?? new(null), ct)))
          .RequireAuthorization(Policies.Technician)
          .WithSummary("Submit for verification (needs a finding and at least one photo)");

        // ---------------------------------------------------------------- FR-6.10, FR-7.10 history
        api.MapGet("/equipment/{id:guid}/history", ([AsParameters] ListQuery q, Guid id, AquawiseDbContext db,
            ICurrentUser cu, CancellationToken ct) => HistoryAsync(q, db, cu, w => w.EquipmentId == id, ct))
          .WithTags("Work orders").RequireAuthorization()
          .WithSummary("Past and current work orders on this equipment, newest first");

        api.MapGet("/zones/{id:guid}/history", ([AsParameters] ListQuery q, Guid id, AquawiseDbContext db,
            ICurrentUser cu, CancellationToken ct) => HistoryAsync(q, db, cu, w => w.ZoneId == id, ct))
          .WithTags("Work orders").RequireAuthorization()
          .WithSummary("Past and current work orders in this zone, newest first");
    }

    // Maintenance history is shared knowledge: technicians see every order of their facilities here,
    // read-only, so they know what was done before (persona Kuya Dodong).
    private static async Task<IResult> HistoryAsync(ListQuery q, AquawiseDbContext db, ICurrentUser cu,
        Expression<Func<WorkOrder, bool>> filter, CancellationToken ct)
    {
        var visible = db.VisibleFacilityIds(cu);
        return Results.Ok(await db.WorkOrders.AsNoTracking()
            .Where(w => visible.Contains(w.FacilityId)).Where(filter)
            .OrderByDescending(w => w.CreatedAt)
            .ToPagedAsync(q, WorkOrderProjections.ToSummary, ct));
    }

    private static IResult ToResult<T>(Result<T> r) => r.Ok ? Results.Ok(r.Value) : r.Error!.ToResult();

    private static IResult Created(Result<WorkOrderDto> r) =>
        r.Ok ? Results.Created($"/api/work-orders/{r.Value!.Id}", r.Value) : r.Error!.ToResult();
}
