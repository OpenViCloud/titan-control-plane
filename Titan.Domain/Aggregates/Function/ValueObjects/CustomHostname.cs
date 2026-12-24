using Titan.Domain.Exceptions;
using Titan.Domain.Model;

namespace Titan.Domain.Aggregates.Function;

/// A hostname of the customer's own domain, as stored: lower case, no trailing dot
/// (titan-ops features/ovc-function/design.md#function-custom-domain). The rule lives here so no path builds a hostname
/// the API never allowed; also runs when EF materialises a row.
public sealed record CustomHostname : ValueObject
{
    public const int MaxLength = 253;
    public const int MaxLabelLength = 63;

    /// Titan's own domains: the function URLs' and the site's. Neither, nor a name under them, is a customer's.
    public static readonly IReadOnlyList<string> ReservedDomains = ["ovc-run.com", "openvicloud.com"];

    public string Value { get; private init; } = default!;

    private CustomHostname() { }

    public static CustomHostname Parse(string? value)
    {
        string typed = (value ?? "").Trim();
        // ASCII only, checked before lower-casing: the Kelvin sign lower-cases to an ASCII k.
        bool ascii = typed.All(char.IsAscii);
        string name = typed.ToLowerInvariant();
        if (name.EndsWith('.'))
        {
            name = name[..^1];
        }
        if (!ascii || !IsAName(name))
        {
            throw new BusinessException("INVALID_FUNCTION_HOSTNAME",
                "A hostname is a DNS name of two labels or more, each 1 to 63 letters, digits or hyphens not starting or "
                + "ending with a hyphen, 253 characters at most, not all digits in its last label, and no wildcard.");
        }
        if (IsReserved(name))
        {
            throw new BusinessException("INVALID_FUNCTION_HOSTNAME",
                $"A hostname cannot be {string.Join(" or ", ReservedDomains)}, or a name under them.");
        }
        return new CustomHostname { Value = name };
    }

    private static bool IsAName(string name)
    {
        if (name.Length == 0 || name.Length > MaxLength)
        {
            return false;
        }
        string[] labels = name.Split('.');
        if (labels.Length < 2)
        {
            return false;
        }
        foreach (string label in labels)
        {
            if (!IsALabel(label))
            {
                return false;
            }
        }
        return !labels[^1].All(char.IsAsciiDigit);
    }

    private static bool IsALabel(string label)
    {
        if (label.Length == 0 || label.Length > MaxLabelLength)
        {
            return false;
        }
        if (label[0] == '-' || label[^1] == '-')
        {
            return false;
        }
        return label.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
    }

    private static bool IsReserved(string name) =>
        ReservedDomains.Any(domain => name == domain || name.EndsWith("." + domain, StringComparison.Ordinal));

    public override string ToString() => Value;
}
