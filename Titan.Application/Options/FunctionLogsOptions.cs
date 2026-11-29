using Microsoft.Extensions.Options;

namespace Titan.Application.Options;

/// The function cluster's VictoriaLogs as the control plane reaches it (titan-ops features/ovc-function/design.md#function-logs),
/// with its Basic Auth.
public class FunctionLogsOptions
{
    public const string SectionName = "FunctionLogs";

    /// The store's origin, e.g. http://host.lima.internal:9428.
    public string Url { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";

    public string? Problem()
    {
        bool isAnOrigin = Uri.TryCreate(Url.Trim(), UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0;
        if (!isAnOrigin)
        {
            return $"{SectionName}__Url must be an http or https URL of the store's origin, without credentials, path, query or fragment";
        }
        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
        {
            return $"{SectionName}__Username and {SectionName}__Password are required";
        }
        return null;
    }
}

/// Required only where a function cluster is configured; elsewhere (prd today) the section is not read at all.
public sealed class FunctionLogsValidation(FunctionClusterOptions functionClusters) : IValidateOptions<FunctionLogsOptions>
{
    public ValidateOptionsResult Validate(string? name, FunctionLogsOptions options)
    {
        if (functionClusters.Clusters.Count == 0)
        {
            return ValidateOptionsResult.Success;
        }
        string? problem = options.Problem();
        return problem is null
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{problem} (required while {FunctionClusterOptions.SectionName} names a cluster)");
    }
}
