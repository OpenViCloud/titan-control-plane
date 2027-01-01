using System.Security.Cryptography;
using System.Text;
using Titan.Application.Abstractions;

namespace Titan.Tests.Fakes;

// The code registry in memory: the runtime copies made, the function images pushed (by digest) and deleted.
public class FakeFunctionImageRegistry : IFunctionImageRegistry
{
    public const string PullHost = "localhost:5100";

    public List<string> RuntimeCopies { get; } = [];
    public HashSet<string> Images { get; } = [];
    public List<string> DeletedImages { get; } = [];
    public bool Fails { get; set; }
    /// The digest a test gives the versions it makes without an upload.
    public string SeededDigest { get; set; } = "sha256:" + new string('f', 64);

    /// As the real registry does, a push names an image by its content: the same code on the same runtime is one image.
    public static string DigestOf(string runtimeImage, FunctionCodeLayer layer) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(runtimeImage + layer.Digest)));

    public Task EnsureRuntimeCopyAsync(string runtimeName, string runtimeImage, CancellationToken ct)
    {
        ThrowIfFailing();
        RuntimeCopies.Add(runtimeName);
        return Task.CompletedTask;
    }

    public Task<string> PushFunctionImageAsync(string runtimeName, string runtimeImage, Guid tenantId, Guid functionId,
        Guid versionId, FunctionCodeLayer layer, CancellationToken ct)
    {
        ThrowIfFailing();
        string digest = DigestOf(runtimeImage, layer);
        Images.Add(digest);
        Tags[versionId] = digest;
        return Task.FromResult(digest);
    }

    public Task<bool> HasFunctionImageAsync(Guid tenantId, Guid functionId, string digest, CancellationToken ct)
    {
        ThrowIfFailing();
        return Task.FromResult(Images.Contains(digest));
    }

    /// The digest each version's tag names: a push sets it, and a test for the image of an upload it did not run.
    public Dictionary<Guid, string> Tags { get; } = [];

    public Task<string?> FindFunctionImageAsync(Guid tenantId, Guid functionId, Guid versionId, CancellationToken ct)
    {
        ThrowIfFailing();
        return Task.FromResult(Tags.GetValueOrDefault(versionId));
    }

    public Task DeleteFunctionImageAsync(Guid tenantId, Guid functionId, string digest, CancellationToken ct)
    {
        ThrowIfFailing();
        Images.Remove(digest);
        DeletedImages.Add(digest);
        return Task.CompletedTask;
    }

    public string PullReference(Guid tenantId, Guid functionId, string digest) => $"{PullHost}/fn/{tenantId}/{functionId}@{digest}";

    private void ThrowIfFailing()
    {
        if (Fails)
        {
            throw new FunctionArtifactException("The registry did not answer.");
        }
    }
}
