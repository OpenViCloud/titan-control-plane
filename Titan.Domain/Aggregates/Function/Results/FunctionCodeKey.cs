namespace Titan.Domain.Aggregates.Function;

/// Whose zip a key of the function bucket is (Function.ReadCodeKey). The version may have no row: an upload writes its zip
/// before its row.
public sealed record FunctionCodeKey(Guid TenantId, Guid FunctionId, Guid VersionId);
