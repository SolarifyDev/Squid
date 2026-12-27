using System.Globalization;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>
/// The variables the project's example environment file names, sorted by who can give each a value. A real environment file is only looked for, never read: what is
/// recorded of it is that it is there.
/// </summary>
public sealed class EnvExampleInspector : IPackageInspector
{
    public const int MaxVariables = 100;

    // In order of preference: a variable named by several files is taken from the first.
    public static readonly string[] ExampleFiles = [".env.example", ".env.sample", ".env.template", ".env.dist", ".env.local.example", "env.example", "example.env"];

    public static readonly string[] RealFiles = [".env", ".env.local", ".env.production", ".env.production.local", ".env.development", ".env.development.local", ".env.staging"];

    public IReadOnlyCollection<string> FilesToRead => ExampleFiles;

    public IReadOnlyCollection<string> FilesToProbe => RealFiles;

    public async Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        foreach (var file in RealFiles.Where(context.HasFile)) context.AddFinding(RealFile(file));

        var variables = new Dictionary<string, PackageVariable>(StringComparer.Ordinal);

        foreach (var file in ExampleFiles) await CollectAsync(context, file, variables, ct).ConfigureAwait(false);

        Record(context, variables.Values);
    }

    private static async Task CollectAsync(PackageInspectionContext context, string file, Dictionary<string, PackageVariable> variables, CancellationToken ct)
    {
        var text = await context.TryReadTextAsync(file, ct).ConfigureAwait(false);

        if (text == null) return;

        var parsed = EnvExampleParser.Parse(text).ToList();

        if (parsed.Find(e => e.DoubtfulLines > 0) is { } doubtful) context.AddFinding(LinesSkipped(file, doubtful));

        // Within one file the last assignment is the one that counts, as when the file is loaded.
        var entries = parsed.GroupBy(e => e.Name, StringComparer.Ordinal).Select(g => g.Last()).OrderBy(e => e.Line);

        // One more than is kept, so it is known that there were more.
        foreach (var entry in entries.Where(e => !variables.ContainsKey(e.Name)).Take(MaxVariables + 1 - variables.Count))
            variables.Add(entry.Name, VariableClassifier.Classify(entry, file));
    }

    private static void Record(PackageInspectionContext context, IReadOnlyCollection<PackageVariable> variables)
    {
        foreach (var variable in variables.Take(MaxVariables)) context.AddVariable(variable);

        if (variables.Count > MaxVariables) context.AddFinding(Truncated(variables.ElementAt(MaxVariables).Source));
    }

    private static PackageFinding RealFile(string file) => new() { Key = PackageFindingKeys.EnvironmentFile, Value = file, Source = new PackageFindingSource { File = file }, Confidence = FindingConfidence.High, NeedsPerson = true };

    private static PackageFinding LinesSkipped(string file, EnvExampleEntry entry) => new() { Key = PackageFindingKeys.VariableLinesSkipped, Value = entry.DoubtfulLines.ToString(CultureInfo.InvariantCulture), Source = new PackageFindingSource { File = file, Line = entry.Line }, Confidence = FindingConfidence.Medium, NeedsPerson = true };

    private static PackageFinding Truncated(PackageFindingSource source) => new() { Key = PackageFindingKeys.VariablesTruncated, Value = MaxVariables.ToString(CultureInfo.InvariantCulture), Source = source, Confidence = FindingConfidence.High, NeedsPerson = true };
}
