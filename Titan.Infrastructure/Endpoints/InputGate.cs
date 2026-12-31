using System.Text.Json;
using System.Text.RegularExpressions;

namespace Titan.Infrastructure.Endpoints;

/// What text a customer may send (titan-ops architecture/http-contract.md#input-gate). SQL here takes its values as
/// parameters and the portals escape what they show; the gate is for a later reader of a stored value that does neither.
public static class InputGate
{
    private const string RefusedCharacters = "<>'\";\\${}|&=`";
    private const int MaxPathLength = 200;
    private const string ControlCharacter = "control-character";
    private const string RefusedCharacter = "refused-character";
    private const string SqlWord = "sql-word";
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
    public static string? RefusalOf(JsonElement body, IReadOnlyCollection<string> freeText)
    {
        Refusal? refusal = FindRefusal(body, freeText, isTopLevel: true, isFreeText: false);
        if (refusal == null)
        {
            return null;
        }
        return refusal.Path == null ? $"A field name {refusal.Reason}" : $"'{refusal.Path}' {refusal.Reason}";
    }

    /// A free-text value: PostgreSQL stores no NUL in a text column.
    public static string? RefusalOfFreeText(string field, string value)
    {
        string? reason = ReasonToRefuseFreeText(value);
        return reason == null ? null : $"'{field}' {reason}";
    }

    // Path leads from the element that was asked to the refused value; null when a field name is refused, which is not repeated.
    private sealed record Refusal(string? Path, string Reason)
    {
        public Refusal Under(string parent)
        {
            if (Path == null)
            {
                return this;
            }
            string separator = Path.Length == 0 || Path[0] == '[' ? "" : ".";
            return this with { Path = Cut(Cut(parent) + separator + Path) };
        }

        // The caller chooses how long a field name is, so an answer holds the start of a long path only.
        private static string Cut(string text) => text.Length <= MaxPathLength ? text : text[..(MaxPathLength - 1)] + "…";
    }

    // The path is built on the way back from a refusal: built on the way down, it costs the length of a field name for every
    // item under it, and the caller chooses both.
    private static Refusal? FindRefusal(JsonElement element, IReadOnlyCollection<string> freeText, bool isTopLevel, bool isFreeText)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                if (!TryRead(element.GetString, out string value))
                {
                    return new Refusal("", "is not valid Unicode text.");
                }
                string? reasonOfValue = isFreeText ? ReasonToRefuseFreeText(value) : ReasonToRefuse(value);
                return reasonOfValue == null ? null : new Refusal("", reasonOfValue);

            case JsonValueKind.Array:
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    Refusal? refusal = FindRefusal(item, freeText, isTopLevel: false, isFreeText);
                    if (refusal != null)
                    {
                        return refusal.Under($"[{index}]");
                    }
                    index++;
                }
                return null;

            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (!TryRead(() => property.Name, out string name))
                    {
                        return new Refusal(null, "is not valid Unicode text.");
                    }
                    string? reasonOfName = ReasonToRefuse(name);
                    if (reasonOfName != null)
                    {
                        return new Refusal(null, reasonOfName);
                    }
                    // The binder matches field names in any case, so the exemption does too.
                    bool fieldIsFreeText = isFreeText || (isTopLevel && freeText.Contains(name, StringComparer.OrdinalIgnoreCase));
                    Refusal? refusal = FindRefusal(property.Value, freeText, isTopLevel: false, fieldIsFreeText);
                    if (refusal != null)
                    {
                        return refusal.Under(name);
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

    private static string? ReasonToRefuseFreeText(string text) =>
        text.Contains('\0') ? "must not contain a NUL character." : null;

    private static string? ReasonToRefuse(string text) => RuleBrokenBy(text) switch
    {
        ControlCharacter => "must not contain control characters.",
        RefusedCharacter => "must not contain any of < > ' \" ; \\ $ { } | & = ` -- /*.",
        SqlWord => "must not contain an SQL keyword, such as select or drop, as a word of its own.",
        _ => null,
    };

    /// The name of the rule that refuses text, or null when it may pass.
    public static string? RuleBrokenBy(string text)
    {
        if (text.Any(char.IsControl))
        {
            return ControlCharacter;
        }
        if (text.AsSpan().ContainsAny(RefusedCharacters) || RefusedSequences.Any(s => text.Contains(s, StringComparison.Ordinal)))
        {
            return RefusedCharacter;
        }
        if (SqlKeyword.IsMatch(text))
        {
            return SqlWord;
        }
        return null;
    }
}
