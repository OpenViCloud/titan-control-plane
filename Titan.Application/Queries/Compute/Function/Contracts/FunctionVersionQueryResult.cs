using Titan.Domain.Aggregates.Function;

namespace Titan.Application.Queries.Compute.Function.Contracts;

// A kept version, as the customer sees it: the runtime by name, not the image, and the zip's digest so a client can
// tell which code it uploaded (titan-ops features/ovc-function/design.md#function-versions); its variables verbatim, the
// secret version each secret variable pinned, never a value, and its schedule
// (titan-ops features/ovc-function/design.md#function-config).
public record FunctionVersionQueryResult(
    Guid Id,
    int Number,
    string Runtime,
    string? Handler,
    int MemoryMiB,
    int TimeoutSeconds,
    int CronTimeoutSeconds,
    int MinInstances,
    int MaxInstances,
    string CodeSha256,
    long CodeBytes,
    Dictionary<string, string> Env,
    Dictionary<string, FunctionVersionSecretQueryResult> Secrets,
    string? Schedule,
    DateTimeOffset CreatedAt)
{
    public static FunctionVersionQueryResult From(FunctionVersion v) =>
        new(v.Id, v.Number, v.RuntimeName, v.Handler, v.MemoryMiB, v.TimeoutSeconds, v.CronTimeoutSeconds, v.MinInstances, v.MaxInstances, v.CodeSha256, v.CodeBytes,
            new Dictionary<string, string>(v.Env, StringComparer.Ordinal),
            v.SecretRefs.ToDictionary(r => r.EnvName, r => new FunctionVersionSecretQueryResult(r.SecretName, r.Version), StringComparer.Ordinal),
            v.Schedule, v.CreatedAt);
}
