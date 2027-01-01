namespace Titan.Application.Options;

/// Where a function answers: "<scheme>://<Knative Service>.<domain>", the domain template of the function cluster's
/// Knative (titan-ops features/ovc-function/design.md#function-url). Dev: http and fn.localhost.
public class FunctionUrlOptions
{
    public const string SectionName = "FunctionUrl";

    public string Scheme { get; set; } = "https";
    public string Domain { get; set; } = "";

    /// Null until a version has run (Function.ServedName), or while no domain is configured.
    public string? UrlOf(string? servedName)
    {
        if (string.IsNullOrEmpty(servedName) || string.IsNullOrWhiteSpace(Domain))
        {
            return null;
        }
        return $"{Scheme}://{servedName}.{Domain}";
    }

    /// The name a customer points a custom hostname's CNAME at: the fallback origin of the Cloudflare zone of the
    /// function domain, null while no domain is configured
    /// (titan-ops features/ovc-function/design.md#function-custom-domain).
    public string? CustomHostnameTarget
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Domain))
            {
                return null;
            }
            return $"domains.{Domain}";
        }
    }
}
