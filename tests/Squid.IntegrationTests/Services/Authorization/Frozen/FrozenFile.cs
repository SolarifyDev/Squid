using System.Runtime.CompilerServices;

namespace Squid.IntegrationTests.Services.Authorization.Frozen;

/// <summary>
/// A reviewed file of what callers may do and see. A line that changes is a change for people who already use Squid, never something to
/// write again to make a test pass; a new line is a new message and needs a reviewer. The test leaves what it found next to its binaries.
/// </summary>
public static class FrozenFile
{
    private const int ShownDifferences = 40;

    public static void ShouldMatch(string name, string foundBy, IReadOnlyList<string> found, Func<string, string, string> explain)
    {
        var frozenPath = Path.Combine(FolderOfThisFile(), name);
        var foundPath = Path.Combine(AppContext.BaseDirectory, $"{foundBy}.{name}");
        var frozen = File.Exists(frozenPath) ? File.ReadAllLines(frozenPath) : [];

        File.WriteAllLines(foundPath, found);

        var differences = Differences(frozen, found, explain).ToList();

        if (differences.Count == 0 && frozen.SequenceEqual(found)) return;

        throw new ShouldAssertException($"Access differs from {name} in {differences.Count} lines. Now: {foundPath}\n{string.Join("\n", differences.Take(ShownDifferences))}");
    }

    public static string[] Read(string name) => File.ReadAllLines(Path.Combine(FolderOfThisFile(), name));

    private static IEnumerable<string> Differences(string[] frozen, IReadOnlyList<string> found, Func<string, string, string> explain)
    {
        var before = frozen.Select((line, i) => (line, i)).ToDictionary(x => KeyOf(x.line, x.i), x => x.line);
        var after = found.Select((line, i) => (line, i)).ToDictionary(x => KeyOf(x.line, x.i), x => x.line);

        foreach (var (key, line) in before)
        {
            if (!after.TryGetValue(key, out var now)) yield return $"GONE    {key}";
            else if (now != line) yield return $"CHANGED {key}: {explain(line, now)}";
        }

        foreach (var key in after.Keys.Where(key => !before.ContainsKey(key))) yield return $"NEW     {key}";
    }

    // A line is "key : what was found"; lines that explain the file have no key of their own.
    private static string KeyOf(string line, int index) => line.IndexOf(" : ", StringComparison.Ordinal) is var at and > 0 ? line[..at].TrimEnd() : $"#{index} {line}";

    private static string FolderOfThisFile([CallerFilePath] string path = null) => Path.GetDirectoryName(path);
}
