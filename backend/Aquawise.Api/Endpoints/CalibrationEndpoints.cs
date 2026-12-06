using Aquawise.Api.Auth;
using Aquawise.Api.Calibration;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Aquawise.Api.Endpoints;

public sealed record SensorRef(Guid ChannelId, string DeviceCode, string ChannelKey, ChannelType Type);

public sealed record TrialDto(Guid Id, Guid ChannelId, TrialStatus Status, DateTimeOffset StartedAt,
    DateTimeOffset? StoppedAt, int? Pulses, decimal? ReferenceLiters, FlowCondition? FlowCondition, decimal? ComputedK,
    UserRef Tester, string? Notes);

public sealed record KFactorDto(Guid Id, decimal KFactor, Guid[] TrialIds, DateTimeOffset EffectiveFrom,
    UserRef? AppliedBy, string? Note);

/// <summary>pendingTrials: completed trials since the active K-factor took effect, ready to apply (FR-8.2).</summary>
public sealed record CalibrationView(SensorRef Sensor, decimal? ActiveKFactor, TrialStats? PendingTrials,
    IReadOnlyList<TrialDto> Trials, IReadOnlyList<KFactorDto> History);

public sealed record StartTrialRequest(FlowCondition? FlowCondition, string? Notes);

public sealed record StopTrialRequest(decimal? ReferenceLiters, FlowCondition? FlowCondition, string? Notes);

public sealed record ApplyCalibrationRequest(Guid[]? TrialIds, string? Note);

public sealed record AccuracyTestDto(Guid Id, SensorRef Sensor, decimal ActualValue, decimal SensorValue, string Unit,
    decimal ErrorAbs, decimal ErrorPct, FlowCondition? FlowCondition, TestResult Result, UserRef TestedBy,
    DateTimeOffset TestedAt, string? Notes);

public sealed record AccuracyTestRequest(Guid? ChannelId, decimal? ActualValue, decimal? SensorValue,
    FlowCondition? FlowCondition, DateTimeOffset? TestedAt, string? Notes);

/// <summary>FR-8.7 one row per sensor. meanAbsError is in the sensor's unit's pass measure: % for flow, cm for tanks.</summary>
public sealed record AccuracySummaryRow(SensorRef Sensor, decimal? ActiveKFactor, int Tests, int Passed,
    decimal? MeanAbsError, string Unit, DateTimeOffset? LastTestedAt, TestResult? LastResult);

/// <summary>
/// F8 calibration and accuracy (PRD §6.4 Calibration). Admin runs trials and tests; the
/// Facility Manager views them (permission matrix).
/// </summary>
public static class CalibrationEndpoints
{
    private const int MinTrials = 3;   // FR-8.2, US-17

    public static void MapCalibrationEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("").WithTags("Calibration");

        g.MapGet("/channels/{id:guid}/calibrations", async (Guid id, AquawiseDbContext db, ICurrentUser cu,
            CancellationToken ct) =>
        {
            if (await SensorAsync(db, cu, id, ct) is not { } sensor) return ApiError.NotFound("Channel").ToResult();
            return Results.Ok(await ViewAsync(db, sensor, ct));
        }).RequireAuthorization(Policies.CalibrationView)
          .WithSummary("K-factor in use, recent trials with their average and spread, and the K-factor history");

        g.MapPost("/channels/{id:guid}/calibration-trials", async (Guid id, StartTrialRequest? req, AquawiseDbContext db,
            ICurrentUser cu, CancellationToken ct) =>
        {
            if (await SensorAsync(db, cu, id, ct) is not { } sensor) return ApiError.NotFound("Channel").ToResult();
            if (sensor.Ref.Type != ChannelType.Flow)
                return ApiError.Validation("channelId", "Only flow sensors are calibrated.").ToResult();
            if (req?.Notes is { Length: > 1000 }) return ApiError.Validation("notes", "At most 1000 characters.").ToResult();

            var trial = new CalibrationTrial
            {
                Id = Guid.CreateVersion7(), ChannelId = id, StartedAt = DateTimeOffset.UtcNow,
                FlowCondition = req?.FlowCondition, TesterUserId = cu.UserId!.Value, Notes = Clean(req?.Notes),
            };
            db.CalibrationTrials.Add(trial);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // REVIEW R20: one running trial per channel, or the pulse count is ambiguous.
                return ApiError.Conflict("TRIAL_RUNNING", "A trial is already running on this sensor. Stop or discard it first.").ToResult();
            }
            return Results.Created($"/api/channels/{id}/calibrations", await TrialAsync(db, trial.Id, ct));
        }).RequireAuthorization(Policies.Admin)
          .WithSummary("Start a calibration trial: the server counts this sensor's pulses from now");

        g.MapPost("/calibration-trials/{id:guid}/stop", async (Guid id, StopTrialRequest req, AquawiseDbContext db,
            ICurrentUser cu, CancellationToken ct) =>
        {
            var trial = await TrialForCallerAsync(db, cu, id, ct);
            if (trial is null) return ApiError.NotFound("Trial").ToResult();
            if (trial.Status != TrialStatus.Running)
                return ApiError.Conflict("INVALID_STATUS_TRANSITION", "This trial is no longer running.").ToResult();
            var v = new Validator()
                .Check(req.ReferenceLiters is > 0 and <= 1000, "referenceLiters", "The measured volume in liters, above 0.")
                .MaxLength("notes", req.Notes, 1000);
            if (!v.IsValid) return v.ToError().ToResult();

            // Pulses of every reading stamped after the start: readings count the pulses of the interval before them.
            var now = DateTimeOffset.UtcNow;
            var pulses = await db.SensorReadings
                .Where(r => r.ChannelId == trial.ChannelId && r.DeviceTs > trial.StartedAt && r.DeviceTs <= now)
                .SumAsync(r => (decimal?)r.RawValue, ct) ?? 0m;
            if (pulses < 1)
                return new ApiError(StatusCodes.Status422UnprocessableEntity, "NO_PULSES",
                    "No pulses were counted since the trial started. Check that the node is online and water flowed.").ToResult();

            trial.Status = TrialStatus.Completed;
            trial.StoppedAt = now;
            trial.Pulses = (int)pulses;
            trial.ReferenceLiters = req.ReferenceLiters;
            trial.FlowCondition = req.FlowCondition ?? trial.FlowCondition;
            trial.ComputedK = CalibrationMath.KFactor(trial.Pulses.Value, req.ReferenceLiters!.Value);
            if (Clean(req.Notes) is { } notes) trial.Notes = notes;
            await db.SaveChangesAsync(ct);
            return Results.Ok(await TrialAsync(db, id, ct));
        }).RequireAuthorization(Policies.Admin)
          .WithSummary("Stop a trial and enter the measured volume: computes pulses and the trial's K-factor");

        g.MapPost("/calibration-trials/{id:guid}/discard", async (Guid id, AquawiseDbContext db, ICurrentUser cu,
            CancellationToken ct) =>
        {
            var trial = await TrialForCallerAsync(db, cu, id, ct);
            if (trial is null) return ApiError.NotFound("Trial").ToResult();
            if (trial.Status == TrialStatus.Discarded) return Results.Ok(await TrialAsync(db, id, ct));
            trial.Status = TrialStatus.Discarded;
            trial.StoppedAt ??= DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(await TrialAsync(db, id, ct));
        }).RequireAuthorization(Policies.Admin)
          .WithSummary("Discard a trial (spilled container, wrong valve): it is kept but never averaged");

        g.MapPost("/channels/{id:guid}/calibration:apply", async (Guid id, ApplyCalibrationRequest req,
            AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            if (await SensorAsync(db, cu, id, ct) is not { } sensor) return ApiError.NotFound("Channel").ToResult();
            var ids = (req.TrialIds ?? []).Distinct().ToArray();
            var ks = await db.CalibrationTrials.AsNoTracking()
                .Where(t => ids.Contains(t.Id) && t.ChannelId == id && t.Status == TrialStatus.Completed)
                .Select(t => t.ComputedK!.Value).ToListAsync(ct);
            var v = new Validator()
                .Check(ks.Count == ids.Length, "trialIds", "Use completed trials of this sensor only.")
                .Check(ids.Length >= MinTrials, "trialIds", $"Apply the average of at least {MinTrials} trials.")
                .MaxLength("note", req.Note, 1000);
            if (!v.IsValid) return v.ToError().ToResult();

            // FR-8.3: takes effect now; the previous value stays in the history.
            var k = CalibrationMath.Stats(ks)!.AverageK;
            var channel = await db.SensorChannels.SingleAsync(c => c.Id == id, ct);
            channel.ActiveKFactor = k;   // audited (sensor_channels)
            db.CalibrationFactors.Add(new CalibrationFactor
            {
                Id = Guid.CreateVersion7(), ChannelId = id, KFactor = k, TrialIds = ids,
                EffectiveFrom = DateTimeOffset.UtcNow, AppliedBy = cu.UserId, Note = Clean(req.Note),
            });
            await db.SaveChangesAsync(ct);
            return Results.Ok(await ViewAsync(db, sensor with { ActiveKFactor = k }, ct));
        }).RequireAuthorization(Policies.Admin)
          .WithSummary("Apply the average K-factor of 3 or more trials; new readings use it at once");

        // ---------------------------------------------------------------- accuracy tests
        g.MapGet("/accuracy-tests", async ([AsParameters] ListQuery q, Guid? facilityId, Guid? channelId,
            DateTimeOffset? from, DateTimeOffset? to, AquawiseDbContext db, ICurrentUser cu, CancellationToken ct) =>
        {
            var query = Tests(db, cu);
            if (facilityId is not null) query = query.Where(t => db.SensorChannels.Any(c => c.Id == t.ChannelId && c.Device.FacilityId == facilityId));
            if (channelId is not null) query = query.Where(t => t.ChannelId == channelId);
            if (from is { } f) query = query.Where(t => t.TestedAt >= f.ToUniversalTime());
            if (to is { } tt) query = query.Where(t => t.TestedAt < tt.ToUniversalTime());
            return Results.Ok(await query.OrderByDescending(t => t.TestedAt).ToPagedAsync(q, ToTestDto(db), ct));
        }).RequireAuthorization(Policies.CalibrationView).WithSummary("Accuracy test records, newest first");

        g.MapPost("/accuracy-tests", async (AccuracyTestRequest req, AquawiseDbContext db, ICurrentUser cu,
            SettingsService settings, CancellationToken ct) =>
        {
            var v = new Validator()
                .Check(req.ChannelId is not null, "channelId", "Required.")
                .Check(req.ActualValue is > 0, "actualValue", "The reference measurement, above 0.")
                .Check(req.SensorValue is >= 0, "sensorValue", "What the sensor reported, 0 or more.")
                .Check(req.TestedAt is null || req.TestedAt <= DateTimeOffset.UtcNow.AddMinutes(5), "testedAt", "Cannot be in the future.")
                .MaxLength("notes", req.Notes, 1000);
            if (!v.IsValid) return v.ToError().ToResult();
            if (await SensorAsync(db, cu, req.ChannelId!.Value, ct) is not { } sensor) return ApiError.NotFound("Channel").ToResult();

            var s = await settings.AllAsync(ct);
            var outcome = CalibrationMath.Accuracy(sensor.Ref.Type, req.ActualValue!.Value, req.SensorValue!.Value,
                SettingsService.Number(s, "accuracy_pass_pct", 5), SettingsService.Number(s, "tank_accuracy_pass_cm", 2));
            if (outcome is null)
                return ApiError.Validation("channelId", "Accuracy tests are for flow and tank-level sensors.").ToResult();

            var test = new AccuracyTest
            {
                Id = Guid.CreateVersion7(), ChannelId = sensor.Ref.ChannelId, ActualValue = req.ActualValue.Value,
                SensorValue = req.SensorValue.Value, Unit = outcome.Unit, FlowCondition = req.FlowCondition,
                Result = outcome.Result, TestedBy = cu.UserId!.Value,
                TestedAt = (req.TestedAt ?? DateTimeOffset.UtcNow).ToUniversalTime(), Notes = Clean(req.Notes),
            };
            db.AccuracyTests.Add(test);
            await db.SaveChangesAsync(ct);
            var dto = await Tests(db, cu).Where(t => t.Id == test.Id).Select(ToTestDto(db)).SingleAsync(ct);
            return Results.Created($"/api/accuracy-tests/{test.Id}", dto);
        }).RequireAuthorization(Policies.Admin)
          .WithSummary("Record an accuracy test; PASS/FAIL comes from the pass marks in system settings");

        g.MapGet("/facilities/{id:guid}/accuracy-summary", async (Guid id, AquawiseDbContext db, ICurrentUser cu,
            CancellationToken ct) =>
        {
            if (!await db.CanSeeFacilityAsync(cu, id, ct)) return ApiError.NotFound("Facility").ToResult();
            var rows = await db.SensorChannels.AsNoTracking()
                .Where(c => c.Device.FacilityId == id && c.DeletedAt == null
                            && (c.Type == ChannelType.Flow || c.Type == ChannelType.TankLevel))
                .OrderBy(c => c.Device.DeviceCode).ThenBy(c => c.ChannelKey)
                .Select(c => new
                {
                    Sensor = new SensorRef(c.Id, c.Device.DeviceCode, c.ChannelKey, c.Type),
                    c.ActiveKFactor,
                    Tests = db.AccuracyTests.Where(t => t.ChannelId == c.Id)
                        .Select(t => new { t.Result, t.ErrorPct, t.ErrorAbs, t.TestedAt }).ToList(),
                })
                .ToListAsync(ct);
            return Results.Ok(rows.Select(r =>
            {
                var flow = r.Sensor.Type == ChannelType.Flow;
                var last = r.Tests.MaxBy(t => t.TestedAt);
                return new AccuracySummaryRow(r.Sensor, r.ActiveKFactor, r.Tests.Count,
                    r.Tests.Count(t => t.Result == TestResult.Pass),
                    r.Tests.Count == 0 ? null
                        : Math.Round(r.Tests.Average(t => Math.Abs(flow ? t.ErrorPct : t.ErrorAbs)), 2),
                    flow ? "%" : "cm", last?.TestedAt, last?.Result);
            }));
        }).WithTags("Calibration").RequireAuthorization(Policies.CalibrationView)
          .WithSummary("Accuracy summary per flow and tank sensor (FR-8.7)");
    }

    // ------------------------------------------------------------------ helpers
    private sealed record Sensor(SensorRef Ref, decimal? ActiveKFactor);

    private static Task<Sensor?> SensorAsync(AquawiseDbContext db, ICurrentUser cu, Guid channelId, CancellationToken ct)
    {
        var visible = db.VisibleFacilityIds(cu);
        return db.SensorChannels.AsNoTracking()
            .Where(c => c.Id == channelId && c.DeletedAt == null && visible.Contains(c.Device.FacilityId))
            .Select(c => new Sensor(new SensorRef(c.Id, c.Device.DeviceCode, c.ChannelKey, c.Type), c.ActiveKFactor))
            .SingleOrDefaultAsync(ct);
    }

    private static Task<CalibrationTrial?> TrialForCallerAsync(AquawiseDbContext db, ICurrentUser cu, Guid id,
        CancellationToken ct)
    {
        var visible = db.VisibleFacilityIds(cu);
        return db.CalibrationTrials.SingleOrDefaultAsync(t => t.Id == id
            && db.SensorChannels.Any(c => c.Id == t.ChannelId && visible.Contains(c.Device.FacilityId)), ct);
    }

    private static async Task<CalibrationView> ViewAsync(AquawiseDbContext db, Sensor sensor, CancellationToken ct)
    {
        var id = sensor.Ref.ChannelId;
        var history = await db.CalibrationFactors.AsNoTracking().Where(f => f.ChannelId == id)
            .OrderByDescending(f => f.EffectiveFrom)
            .Select(f => new KFactorDto(f.Id, f.KFactor, f.TrialIds, f.EffectiveFrom,
                db.Users.Where(u => u.Id == f.AppliedBy).Select(u => new UserRef(u.Id, u.FirstName + " " + u.LastName))
                    .FirstOrDefault(),
                f.Note))
            .ToListAsync(ct);
        var trials = await db.CalibrationTrials.AsNoTracking().Where(t => t.ChannelId == id)
            .OrderByDescending(t => t.StartedAt).Take(30).Select(ToTrialDto).ToListAsync(ct);
        var since = history.FirstOrDefault()?.EffectiveFrom ?? DateTimeOffset.MinValue;
        var pending = trials.Where(t => t.Status == TrialStatus.Completed && t.StartedAt >= since)
            .Select(t => t.ComputedK!.Value).ToList();
        return new CalibrationView(sensor.Ref, sensor.ActiveKFactor, CalibrationMath.Stats(pending), trials, history);
    }

    private static Task<TrialDto> TrialAsync(AquawiseDbContext db, Guid id, CancellationToken ct) =>
        db.CalibrationTrials.AsNoTracking().Where(t => t.Id == id).Select(ToTrialDto).SingleAsync(ct);

    private static readonly System.Linq.Expressions.Expression<Func<CalibrationTrial, TrialDto>> ToTrialDto = t =>
        new TrialDto(t.Id, t.ChannelId, t.Status, t.StartedAt, t.StoppedAt, t.Pulses, t.ReferenceLiters,
            t.FlowCondition, t.ComputedK, new UserRef(t.Tester.Id, t.Tester.FirstName + " " + t.Tester.LastName), t.Notes);

    private static IQueryable<AccuracyTest> Tests(AquawiseDbContext db, ICurrentUser cu)
    {
        var visible = db.VisibleFacilityIds(cu);
        return db.AccuracyTests.AsNoTracking()
            .Where(t => db.SensorChannels.Any(c => c.Id == t.ChannelId && visible.Contains(c.Device.FacilityId)));
    }

    private static System.Linq.Expressions.Expression<Func<AccuracyTest, AccuracyTestDto>> ToTestDto(AquawiseDbContext db) =>
        t => new AccuracyTestDto(t.Id,
            db.SensorChannels.Where(c => c.Id == t.ChannelId)
                .Select(c => new SensorRef(c.Id, c.Device.DeviceCode, c.ChannelKey, c.Type)).First(),
            t.ActualValue, t.SensorValue, t.Unit, t.ErrorAbs, t.ErrorPct, t.FlowCondition, t.Result,
            new UserRef(t.Tester.Id, t.Tester.FirstName + " " + t.Tester.LastName), t.TestedAt, t.Notes);

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
