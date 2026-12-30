using System.Text.RegularExpressions;

namespace Titan.Tests.Infrastructure;

/// The title of an error is read by customers, who know a VM, a network and a volume, not the compute provider behind them.
/// Reads source text: a message built away from its `throw` is invisible to it.
public class CustomerErrorTextTests
{
    private static readonly Regex DomainError = new(
        @"new (?:BusinessException|ConflictException|NotFoundException|BadRequestException)\(\s*""(?<code>[A-Z_]+)"",\s*(?<text>\$?""(?:[^""\\]|\\.)*""(?:\s*\+\s*\$?""(?:[^""\\]|\\.)*"")*)");

    // Thrown on a status a worker reported (/internal), never on a customer's request.
    private const string WorkerReportedAnUnknownStatus = "is not an Incus";

    [Fact]
    public void NoErrorOfADomainRule_NamesTheProvider()
    {
        List<string> files = new[] { "Titan.Domain", "Titan.Application" }
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(RepoRoot.ControlPlane, p), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToList();
        List<Match> errors = files.SelectMany(f => DomainError.Matches(File.ReadAllText(f))).ToList();
        Assert.True(errors.Count > 200, $"only {errors.Count} errors read: the scan is blind");

        var naming = errors
            .Where(m => m.Groups["text"].Value.Contains("Incus", StringComparison.OrdinalIgnoreCase))
            .Where(m => !(m.Groups["code"].Value == "INVALID_STATUS" && m.Groups["text"].Value.Contains(WorkerReportedAnUnknownStatus)))
            .Select(m => $"{m.Groups["code"].Value}: {m.Groups["text"].Value}");

        Assert.Empty(naming);
    }
}
