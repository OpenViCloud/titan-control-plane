using Titan.Application.Abstractions;

namespace Titan.Tests.Fakes;

// The function bucket in memory: the keys written and deleted, the zips it holds to read back, and keys whose delete fails.
public class FakeFunctionCodeStore : IFunctionCodeStore
{
    public List<string> Put { get; } = [];
    public List<string> Deleted { get; } = [];
    public List<string> Read { get; } = [];
    public Dictionary<string, byte[]> Zips { get; } = [];
    public bool PutFails { get; set; }
    public bool GetFails { get; set; }
    public HashSet<string> DeleteFailsFor { get; } = [];

    public async Task GetAsync(string key, string destinationPath, CancellationToken ct)
    {
        if (GetFails || !Zips.TryGetValue(key, out byte[]? zip))
        {
            throw new FunctionArtifactException("The function bucket did not answer.");
        }
        Read.Add(key);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await File.WriteAllBytesAsync(destinationPath, zip, ct);
    }

    public Task PutAsync(string key, string filePath, CancellationToken ct)
    {
        if (PutFails)
        {
            throw new FunctionArtifactException("The function bucket did not answer.");
        }
        Put.Add(key);
        return Task.CompletedTask;
    }

    /// What a listing answers: the objects written before the test, by key, with their dates.
    public Dictionary<string, DateTimeOffset> Stored { get; } = [];
    public bool ListFails { get; set; }

    public Task<IReadOnlyList<FunctionCodeObject>> ListAsync(string prefix, CancellationToken ct)
    {
        if (ListFails)
        {
            throw new FunctionArtifactException("The function bucket did not answer.");
        }
        return Task.FromResult<IReadOnlyList<FunctionCodeObject>>(
            Stored.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(o => new FunctionCodeObject(o.Key, o.Value)).ToList());
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        if (DeleteFailsFor.Contains(key))
        {
            throw new FunctionArtifactException("The function bucket did not answer.");
        }
        Deleted.Add(key);
        Stored.Remove(key);
        return Task.CompletedTask;
    }
}
