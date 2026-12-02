using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Squid.UnitTests.Services.Account.ApiKeys;

/// <summary>
/// GitHub push protection rejects any pushed line holding <c>API-</c> plus 26 or more of <c>[A-Z0-9]</c> (its Octopus Deploy API key pattern), and a
/// rejected commit has to be rewritten. Sample keys are composed at runtime instead (<see cref="SampleApiKeys"/>). The pattern is assembled from pieces
/// so this file does not match it.
/// </summary>
public class NoFullLengthApiKeyLiteralTests
{
    private static readonly Regex FullLengthKey = new("API" + "-" + "[A-Z0-9]" + "{26,}", RegexOptions.Compiled);
    private static readonly string[] ScannedExtensions = [".cs", ".sql", ".json", ".md", ".txt"];

    [Fact]
    public void NoSourceOrTestFile_HoldsAFullLengthApiKeyLiteral()
    {
        var root = FindRepositoryRoot();

        var offenders = new[] { "src", "tests" }.SelectMany(d => Directory.EnumerateFiles(Path.Combine(root, d), "*", SearchOption.AllDirectories)).Where(IsScanned).SelectMany(f => File.ReadLines(f).Select((line, i) => (f, i, line))).Where(x => FullLengthKey.IsMatch(x.line)).Select(x => $"{Path.GetRelativePath(root, x.f)}:{x.i + 1}").ToList();

        offenders.ShouldBeEmpty("a full-length API key literal blocks the push (GitHub secret scanning); build the sample at runtime with SampleApiKeys or ApiKeyMaterial.Generate()");
    }

    [Theory]
    [InlineData("API-FAKE0000000000000000", false)]       // the short Octopus-import stubs push fine and stay
    [InlineData("API-STUBKEY0000000000000001", false)]
    public void Pattern_LeavesTheShortStubsAlone(string line, bool expected)
    {
        FullLengthKey.IsMatch(line).ShouldBe(expected);
    }

    [Fact]
    public void Pattern_FlagsAFullLengthKey()
    {
        FullLengthKey.IsMatch(SampleApiKeys.Current).ShouldBeTrue();
    }

    private static bool IsScanned(string path) => ScannedExtensions.Contains(Path.GetExtension(path)) && !path.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj");

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Squid.sln"))) dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException($"Squid.sln not found above {AppContext.BaseDirectory}");
    }
}
