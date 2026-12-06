using System.Security.Cryptography;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Reports;
using Aquawise.Api.Storage;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

public sealed record GenerateReportRequest(ReportType? Type, ReportFormat? Format, Guid? FacilityId, DateOnly? From,
    DateOnly? To);

/// <summary>downloadUrl is signed and expires (signed_url_ttl_s); fetch the report again for a fresh one.</summary>
public sealed record ReportDto(Guid Id, ReportType Type, ReportFormat Format, Guid FacilityId, DateOnly PeriodFrom,
    DateOnly PeriodTo, UserRef RequestedBy, DateTimeOffset CreatedAt, string? FileName, int? SizeBytes,
    string? DownloadUrl);

/// <summary>
/// FR-9.6/9.7 reports, generated on request (small periods, a few thousand rows at most)
/// and kept in private storage. Admin and Facility Manager: every type; Supervisor:
/// maintenance reports only (permission matrix).
/// </summary>
public static class ReportEndpoints
{
    private const int MaxDays = 366;

    public static void MapReportEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/reports").WithTags("Reports").RequireAuthorization(Policies.WebStaff);

        g.MapPost("/", async (GenerateReportRequest req, AquawiseDbContext db, ICurrentUser cu, ReportBuilder builder,
            IStorageService storage, SettingsService settings, ILoggerFactory logs, CancellationToken ct) =>
        {
            var v = new Validator()
                .Check(req.Type is not null, "type", ApiEnum.Allowed<ReportType>())
                .Check(req.Format is not null, "format", ApiEnum.Allowed<ReportFormat>())
                .Check(req.FacilityId is not null, "facilityId", "Required.")
                .Check(req.From is not null, "from", "Required (YYYY-MM-DD).")
                .Check(req.To is not null, "to", "Required (YYYY-MM-DD).");
            if (req is { From: { } f, To: { } t })
                v.Check(t >= f && t.DayNumber - f.DayNumber < MaxDays, "to", $"On or after from, at most {MaxDays} days.");
            if (!v.IsValid) return v.ToError().ToResult();
            if (!Allowed(cu, req.Type!.Value))
                return ApiError.Forbidden("REPORT_NOT_ALLOWED", "Supervisors can generate maintenance reports only.").ToResult();

            var visible = db.VisibleFacilityIds(cu);
            var facility = await db.Facilities.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == req.FacilityId && x.DeletedAt == null && visible.Contains(x.Id), ct);
            if (facility is null) return ApiError.NotFound("Facility").ToResult();

            var me = await db.Users.AsNoTracking().SingleAsync(u => u.Id == cu.UserId, ct);
            var doc = await builder.BuildAsync(req.Type.Value, facility, req.From!.Value, req.To!.Value, me.FullName, ct);
            var (bytes, mime, ext) = ReportRenderer.Render(doc, req.Format!.Value);

            var reportId = Guid.CreateVersion7();
            var path = $"reports/{facility.Id}/{reportId}.{ext}";
            try
            {
                await storage.PutAsync(path, bytes, mime, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logs.CreateLogger("Reports").LogError(ex, "Saving report {Path} failed", path);
                return new ApiError(StatusCodes.Status503ServiceUnavailable, "STORAGE_UNAVAILABLE",
                    "The report was generated but could not be saved. Try again.").ToResult();
            }

            var file = new MediaFile
            {
                Id = Guid.CreateVersion7(), Kind = MediaKind.ReportFile, StoragePath = path, MimeType = mime,
                SizeBytes = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), UploadedBy = me.Id,
            };
            db.MediaFiles.Add(file);
            db.Reports.Add(new Report
            {
                Id = reportId, Type = req.Type.Value, Format = req.Format.Value, FacilityId = facility.Id,
                PeriodFrom = req.From.Value, PeriodTo = req.To.Value, FileId = file.Id, RequestedBy = me.Id,
            });
            await db.SaveChangesAsync(ct);

            var dto = (await ToDtosAsync(db.Reports.Where(r => r.Id == reportId), storage, settings, ct)).Single();
            return Results.Created($"/api/reports/{reportId}", dto);
        }).RequireRateLimiting(RateLimits.Heavy)
          .WithSummary("Generate a report (PDF or CSV) for a facility and period of local dates");

        g.MapGet("/", async ([AsParameters] ListQuery q, Guid? facilityId, string? type, AquawiseDbContext db,
            ICurrentUser cu, IStorageService storage, SettingsService settings, CancellationToken ct) =>
        {
            if (!ApiEnum.TryParse<ReportType>(type, out var rt))
                return ApiError.Validation("type", ApiEnum.Allowed<ReportType>()).ToResult();
            var query = Visible(db, cu);
            if (facilityId is not null) query = query.Where(r => r.FacilityId == facilityId);
            if (rt is not null) query = query.Where(r => r.Type == rt);

            var total = await query.CountAsync(ct);
            var items = await ToDtosAsync(query.OrderByDescending(r => r.CreatedAt)
                .Skip((q.SafePage - 1) * q.SafePageSize).Take(q.SafePageSize), storage, settings, ct);
            return Results.Ok(new Paged<ReportDto>(items, q.SafePage, q.SafePageSize, total));
        }).WithSummary("Past reports, newest first, with fresh download links");

        g.MapGet("/{id:guid}", async (Guid id, AquawiseDbContext db, ICurrentUser cu, IStorageService storage,
            SettingsService settings, CancellationToken ct) =>
        {
            var found = await ToDtosAsync(Visible(db, cu).Where(r => r.Id == id), storage, settings, ct);
            return found.Count == 0 ? ApiError.NotFound("Report").ToResult() : Results.Ok(found[0]);
        }).WithSummary("One report with a fresh download link");
    }

    private static bool Allowed(ICurrentUser cu, ReportType type) =>
        cu.Role is RoleNames.Admin or RoleNames.FacilityManager || type == ReportType.Maintenance;

    private static IQueryable<Report> Visible(AquawiseDbContext db, ICurrentUser cu)
    {
        var visible = db.VisibleFacilityIds(cu);
        var q = db.Reports.AsNoTracking().Where(r => visible.Contains(r.FacilityId));
        return cu.Role == RoleNames.Supervisor ? q.Where(r => r.Type == ReportType.Maintenance) : q;
    }

    private static async Task<List<ReportDto>> ToDtosAsync(IQueryable<Report> query, IStorageService storage,
        SettingsService settings, CancellationToken ct)
    {
        var rows = await query.Include(r => r.File).Include(r => r.RequestedByUser).ToListAsync(ct);
        var paths = rows.Where(r => r.File is not null).Select(r => r.File!.StoragePath).ToList();
        var ttl = TimeSpan.FromSeconds((double)SettingsService.Number(await settings.AllAsync(ct), "signed_url_ttl_s", 3600));
        var urls = paths.Count == 0 ? new Dictionary<string, string>() : await storage.SignAsync(paths, ttl, ct);
        return rows.Select(r => new ReportDto(r.Id, r.Type, r.Format, r.FacilityId, r.PeriodFrom, r.PeriodTo,
            new UserRef(r.RequestedByUser.Id, r.RequestedByUser.FullName), r.CreatedAt,
            r.File is null ? null : FileName(r), r.File?.SizeBytes,
            r.File is not null && urls.TryGetValue(r.File.StoragePath, out var url) ? url : null)).ToList();
    }

    // e.g. water-consumption_2026-11-01_2026-11-30.pdf
    private static string FileName(Report r) =>
        $"{PgLabel.Of(r.Type).ToLowerInvariant().Replace('_', '-')}_{r.PeriodFrom:yyyy-MM-dd}_{r.PeriodTo:yyyy-MM-dd}." +
        (r.Format == ReportFormat.Pdf ? "pdf" : "csv");
}
