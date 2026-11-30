using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Titan.Domain.Model;

namespace Titan.Domain.Aggregates.Function;

/// The rules of the key that locks a function's URL (titan-ops features/ovc-function/design.md#function-url): what one
/// looks like, and what is kept of it. The customer makes it, as a token's secret is made; Titan keeps its SHA-256 and
/// never the key, so no instance exists.
public sealed partial record FunctionKeySecret : ValueObject
{
    private FunctionKeySecret() { }

    public static bool IsWellFormed(string key) => KeyShape().IsMatch(key);

    /// Lower-case hex of the SHA-256 of the key's UTF-8 text: what the adapter in the function's runtime compares.
    public static string HashOf(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    // \z, not $: a line feed at the end is not a key
    [GeneratedRegex(@"^ovcf_[A-Za-z0-9_-]{43}\z")]
    private static partial Regex KeyShape();
}
