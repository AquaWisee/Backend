using Aquawise.Api.Data;

namespace Aquawise.Api.Common;

/// <summary>
/// Parses enum filters from the query string in the same UPPER_SNAKE form the JSON
/// uses (?type=PIPE_SECTION). Minimal APIs' built-in enum binding only accepts the
/// C# member name, case-sensitively.
/// </summary>
public static class ApiEnum
{
    public static bool TryParse<T>(string? value, out T? result) where T : struct, Enum
    {
        result = null;
        if (string.IsNullOrWhiteSpace(value)) return true;   // no filter
        var wanted = value.Trim().ToUpperInvariant();
        foreach (var member in Enum.GetValues<T>())
        {
            if (UpperSnakeNameTranslator.Instance.TranslateMemberName(member.ToString()) == wanted)
            {
                result = member;
                return true;
            }
        }
        return false;
    }

    /// <summary>The "must be one of" message for a bad filter value.</summary>
    public static string Allowed<T>() where T : struct, Enum =>
        "Must be one of: " + string.Join(", ",
            Enum.GetNames<T>().Select(UpperSnakeNameTranslator.Instance.TranslateMemberName)) + ".";
}
