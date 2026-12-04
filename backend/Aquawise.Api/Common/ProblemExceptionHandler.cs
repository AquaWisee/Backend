using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Aquawise.Api.Common;

/// <summary>
/// Turns database constraint violations into problem details with stable codes, so
/// a rule enforced by the schema (unique codes, CHECKs, FKs) reaches the client as
/// a 409/422 instead of a 500. Anything else is logged and returned as a plain 500.
/// </summary>
public sealed class ProblemExceptionHandler(ILogger<ProblemExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken ct)
    {
        var error = exception switch
        {
            DbUpdateException { InnerException: PostgresException pg } => FromPostgres(pg),
            PostgresException pg => FromPostgres(pg),
            BadHttpRequestException bad => ApiError.BadRequest("BAD_REQUEST", bad.Message),
            _ => null,
        };

        if (error is null)
        {
            logger.LogError(exception, "Unhandled exception on {Method} {Path}", http.Request.Method, http.Request.Path);
            error = new ApiError(StatusCodes.Status500InternalServerError, "INTERNAL_ERROR", "Something went wrong.");
        }

        await error.ToResult().ExecuteAsync(http);
        return true;
    }

    private static ApiError? FromPostgres(PostgresException pg) => pg.SqlState switch
    {
        PostgresErrorCodes.UniqueViolation =>
            ApiError.Conflict("DUPLICATE", $"A record with the same unique value already exists ({pg.ConstraintName})."),
        PostgresErrorCodes.ForeignKeyViolation =>
            new ApiError(StatusCodes.Status422UnprocessableEntity, "INVALID_REFERENCE",
                $"A referenced record does not exist ({pg.ConstraintName})."),
        PostgresErrorCodes.CheckViolation =>
            new ApiError(StatusCodes.Status422UnprocessableEntity, "RULE_VIOLATION",
                $"The change breaks a data rule ({pg.ConstraintName})."),
        PostgresErrorCodes.RestrictViolation =>
            new ApiError(StatusCodes.Status422UnprocessableEntity, "RULE_VIOLATION", pg.MessageText),
        _ => null,
    };
}
