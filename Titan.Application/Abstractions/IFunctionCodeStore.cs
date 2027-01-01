namespace Titan.Application.Abstractions;

/// The bucket that keeps every function version's zip, the source of truth for its code
/// (titan-ops features/ovc-function/design.md#code-storage). A failure of the bucket is a FunctionArtifactException.
public interface IFunctionCodeStore
{
    /// Writes the file at filePath to key, streamed, never read into memory whole.
    Task PutAsync(string key, string filePath, CancellationToken ct);

    /// Writes the object at key to the file at destinationPath, streamed, never held in memory whole. A key the bucket
    /// does not have is as much a FunctionArtifactException as a bucket that does not answer: the version row names
    /// code that must be there.
    Task GetAsync(string key, string destinationPath, CancellationToken ct);

    /// Removes key; a key already gone is not an error.
    Task DeleteAsync(string key, CancellationToken ct);

    /// Every object whose key starts with prefix, all pages of the listing.
    Task<IReadOnlyList<FunctionCodeObject>> ListAsync(string prefix, CancellationToken ct);
}

/// One object of the function bucket, and when it was last written.
public record FunctionCodeObject(string Key, DateTimeOffset LastModified);
