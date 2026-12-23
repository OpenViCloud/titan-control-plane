using System.Text.Json;
using System.Text.RegularExpressions;

namespace Titan.Infrastructure.Endpoints;

/// What text a customer may send (titan-ops architecture/http-contract.md#input-gate). SQL here takes its values as
/// parameters and the portals escape what they show; the gate is for a later reader of a stored value that does neither.
public static class InputGate
{
    private const string RefusedCharacters = "<>'\";\\${}|&=`";
    private static readonly string[] RefusedSequences = ["--", "/*"];

    private static readonly Regex SqlKeyword = new(
        @"(^|\s)(select|insert|update|delete|drop|alter|create|truncate|union|exec|execute|grant|revoke)(\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// The sentence that refuses value, or null when it may pass. It names the field and never repeats the value.
    public static string? RefusalOf(string field, string value)
    {
        string? reason = ReasonToRefuse(value);
        return reason == null ? null : $"'{field}' {reason}";
    }

    /// The first refusal among every string and field name of a JSON body, or null. A field of freeText, at the top level
    /// only and with everything under it, takes any text but a NUL; the field names under it are checked as elsewhere.
    public static string? RefusalOf(JsonElement body, IReadOnlyCollection<string> freeText) =>
        RefusalOf(body, path: "", freeText, isFreeText: false);

    /// A free-text value: PostgreSQL stores no NUL in a text column.
    public static string? RefusalOfFreeText(string field, string value) =>
        value.Contains('\0') ? $"'{field}' must not contain a NUL character." : null;

    private static string? RefusalOf(JsonElement element, string path, IReadOnlyCollection<string> freeText, bool isFreeText)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                if (!TryRead(element.GetString, out string value))
                {
                    return $"'{path}' is not valid Unicode text.";
                }
                return isFreeText ? RefusalOfFreeText(path, value) : RefusalOf(path, value);

            case JsonValueKind.Array:
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    string? refusal = RefusalOf(item, $"{path}[{index}]", freeText, isFreeText);
                    if (refusal != null)
                    {
                        return refusal;
                    }
                    index++;
                }
                return null;

            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (!TryRead(() => property.Name, out string name))
                    {
                        return "A field name is not valid Unicode text.";
                    }
                    string? reason = ReasonToRefuse(name);
                    if (reason != null)
                    {
                        return $"A field name {reason}";
                    }
                    bool isTopLevel = path.Length == 0;
                    // The binder matches field names in any case, so the exemption does too.
                    bool fieldIsFreeText = isFreeText || (isTopLevel && freeText.Contains(name, StringComparer.OrdinalIgnoreCase));
                    string? refusal = RefusalOf(property.Value, isTopLevel ? name : $"{path}.{name}", freeText, fieldIsFreeText);
                    if (refusal != null)
                    {
                        return refusal;
                    }
                }
                return null;

            default:
                return null;
        }
    }

    // Half of a surrogate pair parses as JSON and throws only when it is read as a string.
    private static bool TryRead(Func<string?> read, out string text)
    {
        try
        {
            text = read() ?? "";
            return true;
        }
        catch (InvalidOperationException)
        {
            text = "";
            return false;
        }
    }

    private static string? ReasonToRefuse(string text)
    {
        if (text.Any(char.IsControl))
        {
            return "must not contain control characters.";
        }
        if (text.AsSpan().ContainsAny(RefusedCharacters) || RefusedSequences.Any(s => text.Contains(s, StringComparison.Ordinal)))
        {
            return "must not contain any of < > ' \" ; \\ $ { } | & = ` -- /*.";
        }
        if (SqlKeyword.IsMatch(text))
        {
            return "must not contain an SQL keyword, such as select or drop, as a word of its own.";
        }
        return null;
    }
}
