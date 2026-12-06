namespace Aquawise.Api.Common;

/// <summary>
/// An error returned as RFC 7807 problem details with a stable machine code
/// (PRD §6.4), e.g. {"status":409,"title":"...","code":"DUPLICATE"}.
/// </summary>
public sealed record ApiError(int Status, string Code, string Title, IDictionary<string, string[]>? Errors = null)
{
    public static ApiError NotFound(string what) =>
        new(StatusCodes.Status404NotFound, $"{what.ToUpperInvariant().Replace(' ', '_')}_NOT_FOUND", $"{what} not found.");

    public static ApiError Validation(IDictionary<string, string[]> errors) =>
        new(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "One or more fields are invalid.", errors);

    public static ApiError Validation(string field, string message) =>
        Validation(new Dictionary<string, string[]> { [field] = [message] });

    public static ApiError Conflict(string code, string title) => new(StatusCodes.Status409Conflict, code, title);

    public static ApiError Unauthorized(string code, string title) => new(StatusCodes.Status401Unauthorized, code, title);

    public static ApiError Forbidden(string code, string title) => new(StatusCodes.Status403Forbidden, code, title);

    public static ApiError BadRequest(string code, string title) => new(StatusCodes.Status400BadRequest, code, title);

    public IResult ToResult() => Results.Problem(
        statusCode: Status,
        title: Title,
        extensions: Errors is null
            ? new Dictionary<string, object?> { ["code"] = Code }
            : new Dictionary<string, object?> { ["code"] = Code, ["errors"] = Errors });
}

/// <summary>Success value or an <see cref="ApiError"/>.</summary>
public readonly struct Result<T>
{
    public T? Value { get; }
    public ApiError? Error { get; }
    public bool Ok => Error is null;

    private Result(T? value, ApiError? error) { Value = value; Error = error; }

    public static implicit operator Result<T>(T value) => new(value, null);
    public static implicit operator Result<T>(ApiError error) => new(default, error);
}

/// <summary>Collects field errors; empty means valid.</summary>
public sealed class Validator
{
    private readonly Dictionary<string, List<string>> _errors = new();

    public Validator Require(string field, string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) Add(field, "Required.");
        else if (value.Length > maxLength) Add(field, $"At most {maxLength} characters.");
        return this;
    }

    public Validator MaxLength(string field, string? value, int maxLength)
    {
        if (value is not null && value.Length > maxLength) Add(field, $"At most {maxLength} characters.");
        return this;
    }

    public Validator Check(bool condition, string field, string message)
    {
        if (!condition) Add(field, message);
        return this;
    }

    public void Add(string field, string message)
    {
        if (!_errors.TryGetValue(field, out var list)) _errors[field] = list = [];
        list.Add(message);
    }

    public bool IsValid => _errors.Count == 0;

    public ApiError ToError() => ApiError.Validation(_errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
}
