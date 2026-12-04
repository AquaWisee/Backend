using System.Linq.Expressions;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Aquawise.Api.Endpoints;

public sealed record UserDto(Guid Id, string? EmployeeNo, string FirstName, string LastName, string FullName,
    string Email, string? Phone, UserRole Role, RecordStatus Status, DateTimeOffset? LastLoginAt,
    Guid[] FacilityIds, DateTimeOffset CreatedAt);

public sealed record CreateUserRequest(string? EmployeeNo, string FirstName, string LastName, string Email,
    string? Phone, UserRole Role, string Password, Guid[]? FacilityIds);

/// <summary>NewPassword is optional: set it to reset the user's password.</summary>
public sealed record UpdateUserRequest(string? EmployeeNo, string FirstName, string LastName, string Email,
    string? Phone, UserRole Role, Guid[]? FacilityIds, string? NewPassword);

/// <summary>PRD §6.4 Users, FR-11.2 (Admin only).</summary>
public static class Users
{
    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    private static readonly Expression<Func<User, UserDto>> ToDto = u => new UserDto(
        u.Id, u.EmployeeNo, u.FirstName, u.LastName, u.FirstName + " " + u.LastName, u.Email, u.Phone,
        u.Role, u.Status, u.LastLoginAt, u.Facilities.Select(f => f.FacilityId).ToArray(), u.CreatedAt);

    private static readonly Dictionary<string, Expression<Func<User, object?>>> SortKeys = new()
    {
        ["name"] = u => u.LastName,
        ["email"] = u => u.Email,
        ["role"] = u => u.Role,
        ["createdAt"] = u => u.CreatedAt,
        ["lastLoginAt"] = u => u.LastLoginAt,
    };

    public static void MapUserEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/users").WithTags("Users").RequireAuthorization(Policies.Admin);

        g.MapGet("/", async ([AsParameters] ListQuery q, string? role, string? status,
            AquawiseDbContext db, CancellationToken ct) =>
        {
            if (!ApiEnum.TryParse<UserRole>(role, out var roleFilter))
                return ApiError.Validation("role", ApiEnum.Allowed<UserRole>()).ToResult();
            if (!ApiEnum.TryParse<RecordStatus>(status, out var statusFilter))
                return ApiError.Validation("status", ApiEnum.Allowed<RecordStatus>()).ToResult();

            var query = db.Users.AsNoTracking().Where(u => u.DeletedAt == null);
            if (roleFilter is not null) query = query.Where(u => u.Role == roleFilter);
            if (statusFilter is not null) query = query.Where(u => u.Status == statusFilter);
            if (q.Search is { } s)
            {
                var like = $"%{s}%";
                query = query.Where(u => EF.Functions.ILike(u.FirstName + " " + u.LastName, like)
                                      || EF.Functions.ILike(u.Email, like)
                                      || (u.EmployeeNo != null && EF.Functions.ILike(u.EmployeeNo, like)));
            }
            return Results.Ok(await q.ApplySort(query, SortKeys, "name").ToPagedAsync(q, ToDto, ct));
        }).WithSummary("List users");

        g.MapGet("/{id:guid}", async (Guid id, AquawiseDbContext db, CancellationToken ct) =>
            await db.Users.AsNoTracking().Where(u => u.Id == id && u.DeletedAt == null).Select(ToDto)
                .SingleOrDefaultAsync(ct) is { } dto ? Results.Ok(dto) : ApiError.NotFound("User").ToResult())
            .WithSummary("Get a user");

        g.MapPost("/", async (CreateUserRequest req, AquawiseDbContext db, IPasswordHasher<User> hasher,
            CancellationToken ct) =>
        {
            var v = Validate(req.FirstName, req.LastName, req.Email, req.Phone, req.EmployeeNo);
            if (AuthService.ValidatePassword(req.Password) is { } pw) v.Add("password", pw);
            await ValidateFacilities(v, db, req.FacilityIds, ct);
            if (!v.IsValid) return v.ToError().ToResult();

            var user = new User { Id = Guid.CreateVersion7() };
            Apply(user, req.EmployeeNo, req.FirstName, req.LastName, req.Email, req.Phone, req.Role);
            user.PasswordHash = hasher.HashPassword(user, req.Password);
            user.Facilities = (req.FacilityIds ?? []).Distinct()
                .Select(f => new UserFacility { UserId = user.Id, FacilityId = f }).ToList();
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);

            var dto = await db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(ToDto).SingleAsync(ct);
            return Results.Created($"/api/users/{user.Id}", dto);
        }).WithSummary("Create a user (any of the four roles)");

        g.MapPut("/{id:guid}", async (Guid id, UpdateUserRequest req, AquawiseDbContext db,
            IPasswordHasher<User> hasher, AuthService auth, ICurrentUser cu, CancellationToken ct) =>
        {
            var user = await db.Users.Include(u => u.Facilities)
                .SingleOrDefaultAsync(u => u.Id == id && u.DeletedAt == null, ct);
            if (user is null) return ApiError.NotFound("User").ToResult();

            var v = Validate(req.FirstName, req.LastName, req.Email, req.Phone, req.EmployeeNo);
            if (req.NewPassword is not null && AuthService.ValidatePassword(req.NewPassword) is { } pw)
                v.Add("newPassword", pw);
            if (id == cu.UserId && req.Role != UserRole.Admin)
                v.Add("role", "You cannot remove your own admin role.");
            await ValidateFacilities(v, db, req.FacilityIds, ct);
            if (!v.IsValid) return v.ToError().ToResult();

            var roleChanged = user.Role != req.Role;
            Apply(user, req.EmployeeNo, req.FirstName, req.LastName, req.Email, req.Phone, req.Role);

            var wanted = (req.FacilityIds ?? []).ToHashSet();
            user.Facilities.RemoveAll(f => !wanted.Contains(f.FacilityId));
            foreach (var f in wanted.Where(f => user.Facilities.All(x => x.FacilityId != f)))
                user.Facilities.Add(new UserFacility { UserId = user.Id, FacilityId = f });

            if (req.NewPassword is not null) user.PasswordHash = hasher.HashPassword(user, req.NewPassword);
            await db.SaveChangesAsync(ct);
            // A new role or password must not keep working through old sessions.
            if (roleChanged || req.NewPassword is not null) await auth.RevokeAllAsync(user.Id, ct);

            return Results.Ok(await db.Users.AsNoTracking().Where(u => u.Id == id).Select(ToDto).SingleAsync(ct));
        }).WithSummary("Update a user; NewPassword resets the password");

        g.MapPost("/{id:guid}/deactivate", async (Guid id, AquawiseDbContext db, AuthService auth,
            ICurrentUser cu, CancellationToken ct) =>
        {
            if (id == cu.UserId)
                return ApiError.BadRequest("CANNOT_DEACTIVATE_SELF", "You cannot deactivate your own account.").ToResult();
            var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id && u.DeletedAt == null, ct);
            if (user is null) return ApiError.NotFound("User").ToResult();
            user.Status = RecordStatus.Inactive;
            await db.SaveChangesAsync(ct);
            await auth.RevokeAllAsync(id, ct);   // US-19: cannot sign in any more
            return Results.NoContent();
        }).WithSummary("Deactivate a user and end their sessions (US-19)");

        g.MapPost("/{id:guid}/reactivate", async (Guid id, AquawiseDbContext db, CancellationToken ct) =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id && u.DeletedAt == null, ct);
            if (user is null) return ApiError.NotFound("User").ToResult();
            user.Status = RecordStatus.Active;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).WithSummary("Reactivate a user");
    }

    private static Validator Validate(string firstName, string lastName, string email, string? phone, string? employeeNo)
    {
        var v = new Validator()
            .Require("firstName", firstName, 80)
            .Require("lastName", lastName, 80)
            .Require("email", email, 254)
            .MaxLength("phone", phone, 20)
            .MaxLength("employeeNo", employeeNo, 30);
        if (!string.IsNullOrWhiteSpace(email) && !System.Net.Mail.MailAddress.TryCreate(email.Trim(), out _))
            v.Add("email", "Not a valid email address.");
        return v;
    }

    private static async Task ValidateFacilities(Validator v, AquawiseDbContext db, Guid[]? ids, CancellationToken ct)
    {
        if (ids is null || ids.Length == 0) return;
        var distinct = ids.Distinct().ToList();
        var found = await db.Facilities.CountAsync(f => distinct.Contains(f.Id) && f.DeletedAt == null, ct);
        if (found != distinct.Count) v.Add("facilityIds", "One or more facilities do not exist.");
    }

    private static void Apply(User u, string? employeeNo, string firstName, string lastName, string email,
        string? phone, UserRole role)
    {
        u.EmployeeNo = string.IsNullOrWhiteSpace(employeeNo) ? null : employeeNo.Trim();
        u.FirstName = firstName.Trim();
        u.LastName = lastName.Trim();
        u.Email = NormalizeEmail(email);
        u.Phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
        u.Role = role;
    }
}
