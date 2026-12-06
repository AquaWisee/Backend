using System.Security.Cryptography;
using Aquawise.Api.Alerts;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Endpoints;
using Aquawise.Api.Notifications;
using Aquawise.Api.Realtime;
using Aquawise.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Aquawise.Api.WorkOrders;

/// <summary>
/// F6/F7 work orders. Every action is one unit of work: the work order, its append-only
/// event (FR-6.5), the linked alert (PRD §7.2) and the notifications are saved together;
/// live events and pushes go out after the save.
/// </summary>
public sealed class WorkOrderService(AquawiseDbContext db, ICurrentUser cu, LiveEvents live,
    NotificationService notifications, AlertService alerts, IStorageService storage, SettingsService settings,
    ILogger<WorkOrderService> logger)
{
    public static readonly ApiError NotFound = new(StatusCodes.Status404NotFound, "WORK_ORDER_NOT_FOUND", "Work order not found.");

    private static readonly ApiError NotYours = ApiError.Forbidden("WORK_ORDER_NOT_ASSIGNED_TO_YOU",
        "This work order is assigned to someone else. Refresh your list.");

    private static readonly Func<WorkOrder, WorkOrderSummary> ToSummaryFn = WorkOrderProjections.ToSummary.Compile();

    // Side effects collected while an action runs, published after the save.
    private bool _alertChanged;
    private readonly List<(Guid UserId, string Event, string? Note)> _technicianEvents = [];

    private bool IsTechnician => cu.Role == RoleNames.Technician;

    /// <summary>Work orders the caller may read: their facilities' orders; technicians only their own (contract §5.2).</summary>
    public IQueryable<WorkOrder> Readable()
    {
        var visible = db.VisibleFacilityIds(cu);
        var q = db.WorkOrders.AsNoTracking().Where(w => visible.Contains(w.FacilityId));
        return IsTechnician ? q.Where(w => w.AssignedTo == cu.UserId) : q;
    }

    // ------------------------------------------------------------------ read
    public async Task<WorkOrderDto?> DetailAsync(Guid id, CancellationToken ct)
    {
        var w = await Readable()
            .Include(x => x.Zone).Include(x => x.Equipment).Include(x => x.Alert)
            .Include(x => x.AssignedToUser).Include(x => x.CreatedByUser).Include(x => x.VerifiedByUser)
            .SingleOrDefaultAsync(x => x.Id == id, ct);
        if (w is null) return null;

        var updates = await UpdatesAsync(db.WorkOrderUpdates.Where(u => u.WorkOrderId == id), ct);
        var timeline = await db.WorkOrderEvents.AsNoTracking().Where(e => e.WorkOrderId == id).OrderBy(e => e.Id)
            .Select(e => new WorkOrderEventDto(e.Id, e.Type, e.FromStatus, e.ToStatus,
                new UserRef(e.Actor.Id, e.Actor.FirstName + " " + e.Actor.LastName), e.Note, e.OccurredAt))
            .ToListAsync(ct);

        var s = ToSummaryFn(w);
        return new WorkOrderDto(s.Id, s.WoNo, s.Type, s.Title, s.Priority, s.Status, s.Zone, s.Equipment, s.Alert,
            s.AssignedTo, s.TargetDate, s.CreatedAt, s.UpdatedAt,
            w.Instructions, WorkOrderProjections.Ref(w.CreatedByUser), w.AssignedAt, w.SubmittedAt,
            w.VerifiedByUser is { } vb ? WorkOrderProjections.Ref(vb) : null, w.VerifiedAt, w.ClosedAt, w.CancelReason,
            updates.FirstOrDefault(), updates, timeline,
            WorkOrderRules.Allowed(w.Status, cu.Role, w.AssignedTo == cu.UserId));
    }

    public Task<WorkOrderSummary> SummaryAsync(Guid id, CancellationToken ct) =>
        db.WorkOrders.AsNoTracking().Where(w => w.Id == id).Select(WorkOrderProjections.ToSummary).SingleAsync(ct);

    private async Task<List<WorkOrderUpdateDto>> UpdatesAsync(IQueryable<WorkOrderUpdate> query, CancellationToken ct)
    {
        var rows = await query.AsNoTracking()
            .Include(u => u.Technician).Include(u => u.ConfirmedZone).Include(u => u.ConfirmedEquipment)
            .Include(u => u.Photos)
            .OrderByDescending(u => u.CreatedAt)
            .ToListAsync(ct);
        var paths = rows.SelectMany(r => r.Photos).Select(p => p.StoragePath).ToList();
        var urls = paths.Count == 0
            ? new Dictionary<string, string>()
            : await storage.SignAsync(paths, await UrlTtlAsync(ct), ct);

        return rows.Select(u => new WorkOrderUpdateDto(u.Id, WorkOrderProjections.Ref(u.Technician), u.ProblemFound,
            u.Finding,
            u.ConfirmedZone is { } z ? new ZoneRef(z.Id, z.Code, z.Name, z.LocationDescription) : null,
            u.ConfirmedEquipment is { } e ? new EquipmentRef(e.Id, e.Code, e.Name, e.Type) : null,
            u.ConfirmedLocationText, u.ActionTaken,
            u.Photos.OrderBy(p => p.StoragePath)
                .Where(p => urls.ContainsKey(p.StoragePath))
                .Select(p => new PhotoDto(p.Id, urls[p.StoragePath], p.MimeType, p.SizeBytes)).ToList(),
            u.CreatedAt)).ToList();
    }

    public async Task<TimeSpan> UrlTtlAsync(CancellationToken ct) =>
        TimeSpan.FromSeconds((double)SettingsService.Number(await settings.AllAsync(ct), "signed_url_ttl_s", 3600));

    /// <summary>FR-6.7: zone flow from 2 h before the alert to the end of the verification window.</summary>
    public async Task<Result<VerificationReadings>> VerificationAsync(Guid id, CancellationToken ct)
    {
        var w = await Readable().Include(x => x.Alert).Include(x => x.Equipment).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (w is null) return NotFound;
        if ((w.ZoneId ?? w.Equipment?.ZoneId) is not { } zoneId)
            return ApiError.BadRequest("NO_SERIES", "This work order has no zone to chart.");

        var windowMin = SettingsService.Number(await settings.AllAsync(ct), "verification_window_min", 5);
        var windowEnds = w.SubmittedAt?.AddMinutes((double)windowMin);
        var to = windowEnds ?? DateTimeOffset.UtcNow;
        var from = (w.Alert?.StartedAt ?? w.CreatedAt).AddHours(-2);
        if (to - from > TimeSpan.FromHours(48)) from = to.AddHours(-48);   // MINUTE bucket limit

        var tz = await ReadingEndpoints.FacilityZoneAsync(db, w.FacilityId, ct);
        var points = await ReadingEndpoints.FlowPointsAsync(db, zoneId, from, to, SeriesBucket.Minute, tz, ct);
        return new VerificationReadings(new FlowSeries(zoneId, from, to, SeriesBucket.Minute, points),
            w.Alert?.StartedAt, w.SubmittedAt, windowEnds);
    }

    // ------------------------------------------------------------------ create (FR-6.1, FR-6.2)
    public async Task<Result<WorkOrderDto>> CreateAsync(CreateWorkOrderRequest req, Guid? alertId, CancellationToken ct)
    {
        var visible = db.VisibleFacilityIds(cu);
        Alert? alert = null;
        if (alertId is { } aid)
        {
            alert = await db.Alerts.Include(a => a.Zone).Include(a => a.Equipment)
                .SingleOrDefaultAsync(a => a.Id == aid && visible.Contains(a.FacilityId), ct);
            if (alert is null) return ApiError.NotFound("Alert");
            if (alert.Status is not (AlertStatus.Open or AlertStatus.Acknowledged))
                return ApiError.Conflict("INVALID_STATUS_TRANSITION", alert.Status == AlertStatus.InMaintenance
                    ? "This alert already has an open work order."
                    : "This alert is closed.");
        }

        var v = new Validator();
        var zoneId = req.ZoneId ?? alert?.ZoneId;
        var equipmentId = req.EquipmentId ?? alert?.EquipmentId;
        // Tracked on purpose: EF then links them to the new work order (Place() in the notification text).
        var zone = zoneId is { } zid
            ? await db.Zones.SingleOrDefaultAsync(z => z.Id == zid && z.DeletedAt == null && visible.Contains(z.FacilityId), ct)
            : null;
        var equipment = equipmentId is { } eid
            ? await db.Equipment.SingleOrDefaultAsync(e => e.Id == eid && e.DeletedAt == null && visible.Contains(e.FacilityId), ct)
            : null;
        if (zoneId is not null && zone is null) v.Add("zoneId", "Zone not found.");
        if (equipmentId is not null && equipment is null) v.Add("equipmentId", "Equipment not found.");
        if (alert is null && zoneId is null && equipmentId is null) v.Add("zoneId", "Choose a zone or a piece of equipment.");
        if (alert is null && req.Type is null) v.Add("type", ApiEnum.Allowed<WorkOrderType>());

        var facilityId = alert?.FacilityId ?? zone?.FacilityId ?? equipment?.FacilityId;
        if (zone is not null && zone.FacilityId != facilityId) v.Add("zoneId", "The zone is in another facility.");
        if (equipment is not null && equipment.FacilityId != facilityId) v.Add("equipmentId", "The equipment is in another facility.");

        var title = Clean(req.Title) ?? (alert is null ? null : DefaultTitle(alert));
        v.Require("title", title, 150).MaxLength("instructions", req.Instructions, 2000);
        User? tech = null;
        if (req.TechnicianId is not null && facilityId is { } fid) tech = await TechnicianAsync(v, req.TechnicianId, fid, ct);
        if (!v.IsValid) return v.ToError();

        var wo = new WorkOrder
        {
            Id = Guid.CreateVersion7(),
            FacilityId = facilityId!.Value,
            AlertId = alert?.Id,
            Type = req.Type ?? WorkOrderRules.TypeFor(alert!.Type),
            Title = title!,
            Priority = req.Priority ?? (alert is null ? WorkOrderPriority.Medium : WorkOrderRules.PriorityFor(alert.Severity)),
            ZoneId = zone?.Id ?? equipment?.ZoneId,
            EquipmentId = equipment?.Id,
            Instructions = Clean(req.Instructions),
            TargetDate = req.TargetDate,
            CreatedBy = cu.UserId!.Value,
        };
        db.WorkOrders.Add(wo);
        AddEvent(wo, WorkOrderEventType.Created, null, WorkOrderStatus.Reported, null);
        if (alert is not null)
        {
            // PRD §7.2: the alert waits on the work order until it is verified or cancelled.
            alert.Status = AlertStatus.InMaintenance;
            alert.WorkOrderId = wo.Id;
            _alertChanged = true;
        }

        // Two saves in one transaction: the assignment notification needs wo_no, which the database generates.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return ApiError.Conflict("INVALID_STATUS_TRANSITION", "This alert already has an open work order.");
        }
        if (tech is not null)
        {
            AssignTo(wo, tech, null);
            AddEvent(wo, WorkOrderEventType.Assigned, WorkOrderStatus.Reported, wo.Status, null);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);

        live.ToFacility(wo.FacilityId, LiveEventNames.WorkOrderCreated, await SummaryAsync(wo.Id, ct));
        await PublishAsync(wo, null, null, statusChanged: false, ct);
        return (await DetailAsync(wo.Id, ct))!;
    }

    private static string DefaultTitle(Alert a)
    {
        var place = a.Zone?.Name ?? a.Equipment?.Name;
        var title = place is null ? a.Title : $"Inspect {place}: {a.Title}";
        return title.Length > 150 ? title[..150] : title;
    }

    // ------------------------------------------------------------------ actions (contract §5.1)
    public Task<Result<WorkOrderDto>> ChangeStatusAsync(Guid id, ChangeStatusRequest req, CancellationToken ct)
    {
        WorkOrderAction? action = req.Status switch
        {
            WorkOrderStatus.Inspecting => WorkOrderAction.StartInspection,
            WorkOrderStatus.Repairing => WorkOrderAction.StartRepair,
            _ => null,
        };
        if (action is null)
            return Task.FromResult<Result<WorkOrderDto>>(ApiError.Validation("status",
                "Must be INSPECTING or REPAIRING. Submit, verify, return and cancel have their own endpoints."));
        return ActAsync(id, action.Value, WorkOrderEventType.StatusChanged, req.Note, ct);
    }

    public Task<Result<WorkOrderDto>> AssignAsync(Guid id, AssignRequest req, CancellationToken ct) =>
        ActAsync(id, WorkOrderAction.Assign, null, req.Note, ct, async w =>
        {
            var v = new Validator();
            if (req.TechnicianId == w.AssignedTo && w.Status == WorkOrderStatus.Assigned)
                v.Add("technicianId", "Already assigned to this technician.");
            var tech = await TechnicianAsync(v, req.TechnicianId, w.FacilityId, ct);
            if (!v.IsValid) return v.ToError();
            AssignTo(w, tech!, Clean(req.Note));
            return null;
        });

    /// <summary>
    /// Title, priority, instructions, target date of an open order (PRD §4.1: the supervisor may
    /// change the priority). Raising it to HIGH pushes WORK_ORDER_HIGH_PRIORITY to the technician (FR-7.2).
    /// </summary>
    public async Task<Result<WorkOrderDto>> UpdateAsync(Guid id, UpdateWorkOrderRequest req, CancellationToken ct)
    {
        var v = new Validator();
        if (req.Title is not null) v.Require("title", req.Title, 150);
        v.MaxLength("instructions", req.Instructions, 4000);
        if (!v.IsValid) return v.ToError();

        var loaded = await LoadForActionAsync(id, ct);
        if (!loaded.Ok) return loaded.Error!;
        var w = loaded.Value!;
        if (WorkOrder.ClosedStatuses.Contains(w.Status))
            return ApiError.Conflict("INVALID_STATUS_TRANSITION", $"The work order is {PgLabel.Of(w.Status)}; it can't be edited.");

        var raised = req.Priority == WorkOrderPriority.High && w.Priority != WorkOrderPriority.High;
        if (req.Title is not null) w.Title = req.Title.Trim();
        if (req.Priority is { } priority) w.Priority = priority;
        if (req.Instructions is not null) w.Instructions = Clean(req.Instructions);
        if (req.TargetDate is { } target) w.TargetDate = target;
        if (raised && w.AssignedTo is { } tech)
            notifications.Notify([tech], NotificationTypes.WorkOrderHighPriority, $"{w.WoNo} is now HIGH priority",
                $"{Place(w)}: {w.Title}.", w.Id);
        await db.SaveChangesAsync(ct);

        await PublishAsync(w, w.Status, null, statusChanged: true, ct);   // clients refresh the card
        return (await DetailAsync(w.Id, ct))!;
    }

    public Task<Result<WorkOrderDto>> SubmitAsync(Guid id, NoteRequest req, CancellationToken ct) =>
        ActAsync(id, WorkOrderAction.Submit, WorkOrderEventType.Submitted, req.Note, ct, async w =>
        {
            // FR-7.9 across all of the order's updates
            var updates = db.WorkOrderUpdates.Where(u => u.WorkOrderId == w.Id);
            if (!await updates.AnyAsync(u => u.Finding != "", ct))
                return Unprocessable("FINDING_REQUIRED", "Record what you found before submitting.");
            var updateIds = updates.Select(u => (Guid?)u.Id);
            if (!await db.MediaFiles.AnyAsync(m => m.Kind == MediaKind.WorkOrderPhoto && updateIds.Contains(m.WorkOrderUpdateId), ct))
                return Unprocessable("PHOTO_REQUIRED", "Add at least one photo before submitting.");

            w.SubmittedAt = DateTimeOffset.UtcNow;
            var supervisors = await notifications.StaffAsync(w.FacilityId, [UserRole.Supervisor], ct);
            notifications.Notify(supervisors, NotificationTypes.WorkOrderSubmitted, $"{w.WoNo} is ready for verification",
                $"{Place(w)}: {w.Title}.", w.Id);
            return null;
        });

    public Task<Result<WorkOrderDto>> VerifyAsync(Guid id, NoteRequest req, CancellationToken ct) =>
        ActAsync(id, WorkOrderAction.Verify, WorkOrderEventType.Verified, req.Note, ct, w =>
        {
            var now = DateTimeOffset.UtcNow;
            w.VerifiedBy = cu.UserId;
            w.VerifiedAt = now;
            w.ClosedAt = now;
            if (w.Alert is { Status: AlertStatus.InMaintenance } a && a.WorkOrderId == w.Id)
            {
                a.Status = AlertStatus.Resolved;
                a.ClosedBy = cu.UserId;
                a.ClosedAt = now;
                a.CloseReason = $"Repaired under {w.WoNo}";
                _alertChanged = true;
            }
            if (w.AssignedTo is { } tech)
                notifications.Notify([tech], NotificationTypes.WorkOrderCompleted, $"{w.WoNo} verified and closed",
                    Clean(req.Note) ?? $"{Place(w)}: {w.Title}.", w.Id);
            return Task.FromResult<ApiError?>(null);
        });

    public Task<Result<WorkOrderDto>> ReturnAsync(Guid id, NoteRequest req, CancellationToken ct)
    {
        if (Clean(req.Note) is not { } note)
            return Task.FromResult<Result<WorkOrderDto>>(ApiError.Validation("note", "Required: say what still needs doing."));
        return ActAsync(id, WorkOrderAction.Return, WorkOrderEventType.Returned, note, ct, w =>
        {
            w.SubmittedAt = null;
            if (w.AssignedTo is { } tech)
            {
                notifications.Notify([tech], NotificationTypes.WorkOrderReturned, $"{w.WoNo} returned", note, w.Id);
                _technicianEvents.Add((tech, LiveEventNames.WorkOrderReturned, note));
            }
            return Task.FromResult<ApiError?>(null);
        });
    }

    public Task<Result<WorkOrderDto>> CancelAsync(Guid id, CancelRequest req, CancellationToken ct)
    {
        if (Clean(req.Reason) is not { } reason)
            return Task.FromResult<Result<WorkOrderDto>>(ApiError.Validation("reason", "Required."));
        return ActAsync(id, WorkOrderAction.Cancel, WorkOrderEventType.Cancelled, reason, ct, w =>
        {
            var now = DateTimeOffset.UtcNow;
            w.CancelReason = reason;
            w.ClosedAt = now;
            if (w.Alert is { Status: AlertStatus.InMaintenance } a && a.WorkOrderId == w.Id)
            {
                // PRD §7.2: back to the alert queue, still acknowledged.
                a.Status = AlertStatus.Acknowledged;
                a.WorkOrderId = null;
                a.AcknowledgedBy ??= cu.UserId;
                a.AcknowledgedAt ??= now;
                _alertChanged = true;
            }
            return Task.FromResult<ApiError?>(null);
        });
    }

    /// <summary>
    /// Load, check the caller and the move, run the action's own step, then move the status,
    /// append the event and save. <paramref name="eventType"/> null: ASSIGNED or REASSIGNED.
    /// </summary>
    private async Task<Result<WorkOrderDto>> ActAsync(Guid id, WorkOrderAction action, WorkOrderEventType? eventType,
        string? note, CancellationToken ct, Func<WorkOrder, Task<ApiError?>>? step = null)
    {
        note = Clean(note);
        if (note is { Length: > 1000 }) return ApiError.Validation("note", "At most 1000 characters.");

        var loaded = await LoadForActionAsync(id, ct);
        if (!loaded.Ok) return loaded.Error!;
        var w = loaded.Value!;
        if (Check(w, action) is { } denied) return denied;

        var from = w.Status;
        var previousTechnician = w.AssignedTo;
        if (step is not null && await step(w) is { } error) return error;

        w.Status = WorkOrderRules.Next(action, from);
        AddEvent(w, eventType ?? (from == WorkOrderStatus.Reported ? WorkOrderEventType.Assigned : WorkOrderEventType.Reassigned),
            from, w.Status, note);
        await db.SaveChangesAsync(ct);

        await PublishAsync(w, from, previousTechnician, statusChanged: true, ct);
        return (await DetailAsync(w.Id, ct))!;
    }

    private async Task<Result<WorkOrder>> LoadForActionAsync(Guid id, CancellationToken ct)
    {
        var visible = db.VisibleFacilityIds(cu);
        var w = await db.WorkOrders.Include(x => x.Alert).Include(x => x.Zone).Include(x => x.Equipment)
            .SingleOrDefaultAsync(x => x.Id == id && visible.Contains(x.FacilityId), ct);
        if (w is null) return NotFound;
        if (IsTechnician && w.AssignedTo != cu.UserId) return NotYours;
        return w;
    }

    private ApiError? Check(WorkOrder w, WorkOrderAction action) =>
        WorkOrderRules.Allowed(w.Status, cu.Role, w.AssignedTo == cu.UserId).Contains(action)
            ? null
            : ApiError.Conflict("INVALID_STATUS_TRANSITION",
                $"The work order is {PgLabel.Of(w.Status)}; reload it.");

    private void AssignTo(WorkOrder w, User tech, string? note)
    {
        w.AssignedTo = tech.Id;
        w.AssignedAt = DateTimeOffset.UtcNow;
        w.SubmittedAt = null;
        w.Status = WorkOrderStatus.Assigned;
        var body = $"{Place(w)}: {w.Title}. Priority {PgLabel.Of(w.Priority)}." + (note is null ? "" : $" Note: {note}");
        notifications.Notify([tech.Id], NotificationTypes.WorkOrderAssigned, $"New work order {w.WoNo}", body, w.Id);
        _technicianEvents.Add((tech.Id, LiveEventNames.WorkOrderAssigned, note));
    }

    private async Task<User?> TechnicianAsync(Validator v, Guid? technicianId, Guid facilityId, CancellationToken ct)
    {
        if (technicianId is null)
        {
            v.Add("technicianId", "Required.");
            return null;
        }
        // FR-6.3, US-19: an active technician of this facility.
        var tech = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == technicianId && u.DeletedAt == null
            && u.Role == UserRole.Technician && u.Status == RecordStatus.Active
            && u.Facilities.Any(f => f.FacilityId == facilityId), ct);
        if (tech is null) v.Add("technicianId", "Choose an active technician of this facility.");
        return tech;
    }

    private void AddEvent(WorkOrder w, WorkOrderEventType type, WorkOrderStatus? from, WorkOrderStatus? to, string? note) =>
        db.WorkOrderEvents.Add(new WorkOrderEvent
        {
            WorkOrderId = w.Id, Type = type, FromStatus = from, ToStatus = to,
            ActorUserId = cu.UserId!.Value, Note = note, OccurredAt = DateTimeOffset.UtcNow,
        });

    /// <summary>Contract §7 work order events, then the alert's own event when it changed. Sent after the save.</summary>
    private async Task PublishAsync(WorkOrder w, WorkOrderStatus? from, Guid? previousTechnician, bool statusChanged,
        CancellationToken ct)
    {
        var summary = await SummaryAsync(w.Id, ct);
        if (statusChanged)
        {
            var changed = new WorkOrderStatusChanged(summary, from);
            live.ToFacility(w.FacilityId, LiveEventNames.WorkOrderStatusChanged, changed);
            foreach (var tech in new[] { w.AssignedTo, previousTechnician }.OfType<Guid>().Distinct())
                live.ToUser(tech, LiveEventNames.WorkOrderStatusChanged, changed);
        }
        foreach (var (userId, name, note) in _technicianEvents)
            live.ToUser(userId, name, new WorkOrderNoteEvent(summary, note));
        _technicianEvents.Clear();

        if (_alertChanged && w.AlertId is { } alertId)
        {
            var closed = await db.Alerts.AnyAsync(a => a.Id == alertId
                && (a.Status == AlertStatus.Resolved || a.Status == AlertStatus.Dismissed), ct);
            await alerts.PublishAsync(alertId, closed ? LiveEventNames.AlertClosed : LiveEventNames.AlertUpdated, ct);
        }
        _alertChanged = false;
        await live.FlushAsync();
    }

    // ------------------------------------------------------------------ technician update (contract §5.4)
    public async Task<Result<WorkOrderUpdateDto>> AddUpdateAsync(Guid id, HttpRequest http, CancellationToken ct)
    {
        Guid? key = null;
        if (http.Headers["Idempotency-Key"].ToString() is { Length: > 0 } rawKey)
        {
            if (!Guid.TryParse(rawKey, out var k)) return ApiError.Validation("Idempotency-Key", "Must be a UUID.");
            key = k;
        }

        var loaded = await LoadForActionAsync(id, ct);
        if (!loaded.Ok) return loaded.Error!;
        var w = loaded.Value!;

        // FR-7.11: a retry of a form that was already saved returns the saved update.
        if (key is not null && await ExistingUpdateAsync(w.Id, key.Value, ct) is { } saved) return saved;
        if (Check(w, WorkOrderAction.AddUpdate) is { } denied) return denied;

        if (!http.HasFormContentType) return ApiError.Validation("body", "Send multipart/form-data.");
        var form = await http.ReadFormAsync(ct);

        var v = new Validator();
        if (!bool.TryParse(form["problemFound"], out var problemFound)) v.Add("problemFound", "Required: true or false.");
        var finding = Clean(form["finding"]);
        v.Require("finding", finding, 2000)
         .MaxLength("confirmedLocationText", form["confirmedLocationText"], 300)
         .MaxLength("actionTaken", form["actionTaken"], 2000);
        var zoneId = await OptionalIdAsync(v, form, "confirmedZoneId",
            g => db.Zones.AnyAsync(z => z.Id == g && z.FacilityId == w.FacilityId && z.DeletedAt == null, ct));
        var equipmentId = await OptionalIdAsync(v, form, "confirmedEquipmentId",
            g => db.Equipment.AnyAsync(e => e.Id == g && e.FacilityId == w.FacilityId && e.DeletedAt == null, ct));
        if (!v.IsValid) return v.ToError();

        // FR-7.8 photos: count, size, then the real type from the bytes
        var s = await settings.AllAsync(ct);
        var maxCount = (int)SettingsService.Number(s, "photo_max_per_update", 5);
        var maxBytes = (long)SettingsService.Number(s, "photo_max_bytes", 5_242_880);
        var files = form.Files.GetFiles("photos");
        if (files.Count > maxCount) return Unprocessable("TOO_MANY_PHOTOS", $"At most {maxCount} photos per update.");
        var photos = new List<(byte[] Bytes, string Mime)>();
        foreach (var f in files)
        {
            if (f.Length > maxBytes)
                return new ApiError(StatusCodes.Status413PayloadTooLarge, "PHOTO_TOO_LARGE",
                    $"{f.FileName} is larger than {maxBytes / 1_048_576} MB.");
            using var ms = new MemoryStream();
            await f.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            if (WorkOrderRules.PhotoMime(bytes) is not { } mime)
                return new ApiError(StatusCodes.Status415UnsupportedMediaType, "UNSUPPORTED_PHOTO_TYPE",
                    $"{f.FileName} is not a JPEG or PNG image.");
            photos.Add((bytes, mime));
        }

        // Upload first, then the rows; if the rows fail, the objects are removed again.
        var updateId = Guid.CreateVersion7();
        var media = new List<MediaFile>();
        try
        {
            foreach (var (bytes, mime) in photos)
            {
                var path = $"work-orders/{w.Id}/{updateId}/{media.Count + 1}.{(mime == "image/png" ? "png" : "jpg")}";
                await storage.PutAsync(path, bytes, mime, ct);
                media.Add(new MediaFile
                {
                    Id = Guid.CreateVersion7(), Kind = MediaKind.WorkOrderPhoto, WorkOrderUpdateId = updateId,
                    StoragePath = path, MimeType = mime, SizeBytes = bytes.Length,
                    Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), UploadedBy = cu.UserId,
                });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Photo upload for {WoNo} failed", w.WoNo);
            await TryDeleteAsync(media);
            return new ApiError(StatusCodes.Status503ServiceUnavailable, "STORAGE_UNAVAILABLE",
                "The photos could not be saved. Check your connection and tap Retry.");
        }

        db.WorkOrderUpdates.Add(new WorkOrderUpdate
        {
            Id = updateId, WorkOrderId = w.Id, TechnicianId = cu.UserId!.Value, ProblemFound = problemFound,
            Finding = finding!, ConfirmedZoneId = zoneId, ConfirmedEquipmentId = equipmentId,
            ConfirmedLocationText = Clean(form["confirmedLocationText"]), ActionTaken = Clean(form["actionTaken"]),
            IdempotencyKey = key, Photos = media,
        });
        AddEvent(w, WorkOrderEventType.UpdateAdded, w.Status, w.Status, null);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            await TryDeleteAsync(media);
            // Two retries of the same form raced: the other one saved it.
            if (key is not null && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                db.ChangeTracker.Clear();
                if (await ExistingUpdateAsync(w.Id, key.Value, ct) is { } winner) return winner;
            }
            throw;
        }

        return (await UpdatesAsync(db.WorkOrderUpdates.Where(u => u.Id == updateId), ct)).Single();
    }

    private async Task<WorkOrderUpdateDto?> ExistingUpdateAsync(Guid workOrderId, Guid key, CancellationToken ct) =>
        (await UpdatesAsync(db.WorkOrderUpdates.Where(u => u.WorkOrderId == workOrderId && u.IdempotencyKey == key), ct))
        .SingleOrDefault();

    private static async Task<Guid?> OptionalIdAsync(Validator v, IFormCollection form, string field,
        Func<Guid, Task<bool>> exists)
    {
        var raw = form[field].ToString();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Guid.TryParse(raw, out var id) || !await exists(id))
        {
            v.Add(field, "Not found in this work order's facility.");
            return null;
        }
        return id;
    }

    private async Task TryDeleteAsync(List<MediaFile> media)
    {
        if (media.Count == 0) return;
        try
        {
            await storage.DeleteAsync(media.Select(m => m.StoragePath).ToList(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not remove {Count} orphaned photo(s)", media.Count);
        }
    }

    // ------------------------------------------------------------------ helpers
    private static string Place(WorkOrder w) => w.Zone?.Name ?? w.Equipment?.Name ?? "Work order";

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static ApiError Unprocessable(string code, string title) =>
        new(StatusCodes.Status422UnprocessableEntity, code, title);
}
