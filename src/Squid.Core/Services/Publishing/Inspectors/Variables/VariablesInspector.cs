using System.Globalization;
using Squid.Core.Services.Publishing.Inspectors.Compose;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>
/// The variables the project's own files name (an example environment file, <c>app.json</c>, a Compose file), sorted by who can give each a value. A real environment file is only looked for here: what is
/// recorded of it is that it is there.
/// </summary>
public sealed class VariablesInspector : IPackageInspector
{
    public const int MaxVariables = 100;

    // In order of preference: a variable named by several files is taken from the first.
    public static readonly string[] ExampleFiles = [".env.example", ".env.sample", ".env.template", ".env.dist", ".env.local.example", "env.example", "example.env"];

    public static readonly string[] RealFiles = [".env", ".env.local", ".env.production", ".env.production.local", ".env.development", ".env.development.local", ".env.staging"];

    private const string AppJson = "app.json";

    internal static readonly string[] FilesWithVariables = [.. ExampleFiles, AppJson, .. FileMarkerInspector.ComposeFileNames];

    public IReadOnlyCollection<string> FilesToRead { get; } = [.. FilesWithVariables, .. VariableRules.Dockerfiles];

    public IReadOnlyCollection<string> FilesToProbe => RealFiles;

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        foreach (var file in RealFiles.Where(context.HasFile)) context.AddFinding(RealFile(file));

        AddElsewhere(context);

        var variables = new Dictionary<string, PackageVariable>(StringComparer.Ordinal);

        foreach (var (file, entries) in Sources(context).Select(s => (s.File, s.Entries.ToList())))
        {
            if (entries.Find(e => e.DoubtfulLines > 0) is { } doubtful) context.AddFinding(LinesSkipped(file, doubtful));

            Collect(file, entries, variables);
        }

        Record(context, variables.Values);
        GivenBySquid.KeepOnly(context.Facts.Variables, VariableRules.Dockerfiles.SelectMany(context.TextsOf).Any() ? GivenBySquid.ToItsOwnDockerfile : GivenBySquid.WhenItBuilds);

        return Task.CompletedTask;
    }

    // In order of preference: a file made to explain the variables says more about one than the file that sets it.
    internal static IEnumerable<(string File, IEnumerable<ExampleVariable> Entries)> Sources(PackageInspectionContext context)
    {
        foreach (var file in ExampleFiles.SelectMany(context.TextsOf)) yield return (file.Path, EnvExampleParser.Parse(file.Text));

        foreach (var file in context.TextsOf(AppJson)) yield return (file.Path, AppJsonParser.Parse(file.Text));

        // Only of what is built from the package: the variables of a database beside it are not the app's.
        if (ComposeFile.Of(context) is { } compose) yield return (compose.Path, compose.Services.Where(s => s.BuildFolder != null).SelectMany(s => s.Environment));
    }

    // A service that is neither built nor run from an image may get its build from the alias too, so it may be the app.
    private static void AddElsewhere(PackageInspectionContext context)
    {
        if (ComposeFile.Of(context) is not { } compose) return;

        foreach (var (file, line) in compose.Services.Where(s => s.BuildFolder != null || s.Image == null).SelectMany(s => s.VariablesElsewhere)) context.AddFinding(Elsewhere(compose.Path, file, line));
    }

    private static void Collect(string file, IEnumerable<ExampleVariable> entries, Dictionary<string, PackageVariable> variables)
    {
        // Within one file the last assignment is the one that counts, as when the file is loaded.
        var last = entries.Where(e => IsName(e.Name)).GroupBy(e => e.Name, StringComparer.Ordinal).Select(g => g.Last()).OrderBy(e => e.Line);

        // One more than is kept, so it is known that there were more.
        foreach (var entry in last.Where(e => !variables.ContainsKey(e.Name)).Take(MaxVariables + 1 - variables.Count))
            variables.Add(entry.Name, VariableClassifier.Classify(entry, file));
    }

    private static bool IsName(string name) => name.Length is > 0 and <= EnvExampleParser.MaxNameLength && !char.IsAsciiDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static void Record(PackageInspectionContext context, IReadOnlyCollection<PackageVariable> variables)
    {
        foreach (var variable in variables.Take(MaxVariables)) context.AddVariable(variable);

        if (variables.Count > MaxVariables) context.AddFinding(Truncated(variables.ElementAt(MaxVariables).Source));
    }

    private static PackageFinding RealFile(string file) => new() { Key = PackageFindingKeys.EnvironmentFile, Value = file, Source = new PackageFindingSource { File = file }, Confidence = FindingConfidence.High, NeedsPerson = true };

    private static PackageFinding Elsewhere(string compose, string file, int line) => new() { Key = PackageFindingKeys.VariablesElsewhere, Value = file == null ? null : PackageInspectionContext.Cap(file), Source = new PackageFindingSource { File = compose, Line = line }, Confidence = FindingConfidence.High, NeedsPerson = true };

    private static PackageFinding LinesSkipped(string file, ExampleVariable entry) => new() { Key = PackageFindingKeys.VariableLinesSkipped, Value = entry.DoubtfulLines.ToString(CultureInfo.InvariantCulture), Source = new PackageFindingSource { File = file, Line = entry.Line }, Confidence = FindingConfidence.Medium, NeedsPerson = true };

    private static PackageFinding Truncated(PackageFindingSource source) => new() { Key = PackageFindingKeys.VariablesTruncated, Value = MaxVariables.ToString(CultureInfo.InvariantCulture), Source = source, Confidence = FindingConfidence.High, NeedsPerson = true };
}
