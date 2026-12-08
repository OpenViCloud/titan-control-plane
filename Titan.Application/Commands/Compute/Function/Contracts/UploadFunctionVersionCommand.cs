using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Commands.Compute.Function.Contracts;

// One upload (titan-ops features/ovc-function/design.md#code-storage): the function from the route, the config part of
// the form, and the code: the part already on disk at ZipPath, or the code of the kept version FromVersionId instead
// (titan-ops features/ovc-function/design.md#function-versions), exactly one of the two. WorkDir is the upload's own temporary directory, where the
// code layer is written; the endpoint removes both. Env, Secrets and Schedule are the version's configuration
// (titan-ops features/ovc-function/design.md#function-config), empty or null when the config part has none.
public record UploadFunctionVersionCommand(
    Guid FunctionId,
    string? Runtime,
    string? Handler,
    int MemoryMiB,
    int TimeoutSeconds,
    string? ZipPath,
    string WorkDir,
    IReadOnlyDictionary<string, string> Env,
    IReadOnlyDictionary<string, UploadFunctionSecretRef> Secrets,
    string? Schedule,
    Guid? FromVersionId = null,
    int MinInstances = FunctionAggregate.DefaultMinInstances,
    int MaxInstances = FunctionAggregate.DefaultMaxInstances,
    int? CronTimeoutSeconds = null);
