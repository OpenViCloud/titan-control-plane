using System.Text.RegularExpressions;

namespace Titan.Tests.Infrastructure;

/// SQL takes its values as parameters (titan-ops architecture/http-contract.md#input-gate). Of the files below, two build
/// a multi-row INSERT and put only parameter numbers into the text, and the stored text scan names tables and columns it
/// read from the catalog, quoted. Reads source text: a new way to run SQL that the
/// pattern does not name is invisible to it.
public class RawSqlGuardTests
{
    private static readonly string[] BuildTheirSql = ["FunctionUsageStore.cs", "StoredTextScan.cs", "VmMetricStore.cs"];

    private static readonly Regex RawSql = new(
        @"\b(ExecuteSqlRaw(Async)?|FromSqlRaw|SqlQueryRaw|CommandText|NpgsqlCommand|NpgsqlBatchCommand|CreateDbCommand|CreateCommand)\b");

    [Fact]
    public void OnlyTheListedFiles_RunSqlFromAString()
    {
        string[] projects = ["Titan.Host", "Titan.Infrastructure", "Titan.Application", "Titan.Domain"];
        List<string> files = projects
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(RepoRoot.ControlPlane, p), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.True(files.Count > 500, $"only {files.Count} files read: the scan is blind");

        var found = files.Where(f => RawSql.IsMatch(File.ReadAllText(f))).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal);

        Assert.Equal(BuildTheirSql, found);
    }
}
