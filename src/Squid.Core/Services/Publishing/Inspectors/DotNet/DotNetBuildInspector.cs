using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.DotNet;

/// <summary>
/// What building a .NET project without a Dockerfile has to know beforehand: whether there is one web project, which version it is for, and where its packages come from. The path of the project is
/// recorded for a person to read only; the build finds the file again by itself.
/// </summary>
public sealed class DotNetBuildInspector : IPackageInspector
{
    /// <summary>The files NuGet reads its settings from; on Linux it knows these three spellings.</summary>
    public static readonly string[] Settings = ["nuget.config", "NuGet.config", "NuGet.Config"];

    private const string AnySettings = "*/nuget.config";
    private const string SharedProperties = "Directory.Build.props";
    private const string AnySharedProperties = "*/Directory.Build.props";
    private const int MaxNamed = 5;

    private static readonly Regex Web = StackRules.Pattern(DotNetFiles.WebProject);
    private static readonly Regex Test = StackRules.Pattern(DotNetFiles.TestProject);
    private static readonly Regex Targets = StackRules.Pattern(@"<TargetFrameworks?(?:\s[^>]*)?>\s*(?<list>[^<]{1,200})");
    private static readonly Regex Offered = StackRules.Pattern(@"^net(?<version>8|9|10|11)\.0\z");
    private static readonly Regex RunsNode = StackRules.Pattern(@"<Exec\s[^>]*\b(?:npm|npx|pnpm|yarn|bun|node)\b|\.esproj\b");

    public IReadOnlyCollection<string> FilesToProbe { get; } = [];

    public IReadOnlyCollection<string> FilesToRead { get; } = [StackRules.AnyProjectFile, SharedProperties, AnySharedProperties, .. Settings, AnySettings];

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        var projects = context.TextsOf(StackRules.AnyProjectFile).ToList();

        if (projects.Count == 0) return Task.CompletedTask;

        var web = projects.Where(p => Web.IsMatch(p.Text) && !Test.IsMatch(p.Text)).ToList();
        var shared = context.TextsOf(SharedProperties).Concat(context.TextsOf(AnySharedProperties)).DistinctBy(f => f.Path).ToList();

        // First, so that a file this cannot read leaves a project that is not built, and never one whose sources nobody looked at.
        RecordSources(context, [.. projects, .. shared]);

        context.Set(PackageFactKeys.DotNetWebProjects, web.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));

        if (web.Count > 0) context.Set(PackageFactKeys.DotNetProject, string.Join(", ", web.Take(MaxNamed).Select(p => p.Path)));
        if (web.Count == 1) RecordProject(context, web[0], projects, shared);

        return Task.CompletedTask;
    }

    private static void RecordProject(PackageInspectionContext context, PackageTextFile web, List<PackageTextFile> projects, List<PackageTextFile> shared)
    {
        var (asked, file) = TargetsOf(web, shared);

        if (ManifestReader.Matches(RunsNode, web.Text).Any()) context.SetTrue(PackageFactKeys.DotNetNeedsNode);

        if (asked.Count == 0) return;

        context.Set(PackageFactKeys.DotNetTargetsAsked, string.Join(' ', asked));
        context.Set(PackageFactKeys.DotNetTargetsFile, file);

        var offered = VersionsIn(asked);

        if (offered.Count == 0) return;

        context.Set(PackageFactKeys.DotNetTargets, string.Join(' ', offered.Select(Written)));
        context.Set(PackageFactKeys.DotNetSdk, Written(projects.Concat(shared).SelectMany(f => VersionsIn(NamedIn(f.Text))).Concat(offered).Max()));
    }

    // Its own file, or else the nearest folder above it that says something for all of them, as MSBuild does.
    private static (List<string> Named, string File) TargetsOf(PackageTextFile web, List<PackageTextFile> shared)
    {
        if (NamedIn(web.Text) is { Count: > 0 } own) return (own, web.Path);

        var above = shared.Where(f => web.Path.StartsWith(f.Path[..^SharedProperties.Length], StringComparison.Ordinal)).MaxBy(f => f.Path.Length);

        return (above == null ? [] : NamedIn(above.Text), above?.Path);
    }

    private static List<string> NamedIn(string text) => ManifestReader.Matches(Targets, text).SelectMany(m => m.Match.Groups["list"].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct().ToList();

    private static List<int> VersionsIn(List<string> named) => named.Select(n => Offered.Match(n)).Where(m => m.Success).Select(m => int.Parse(m.Groups["version"].Value, System.Globalization.CultureInfo.InvariantCulture)).Order().ToList();

    private static string Written(int version) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{version}.0");

    private static void RecordSources(PackageInspectionContext context, List<PackageTextFile> projects)
    {
        var settings = Settings.Append(AnySettings).SelectMany(context.TextsOf).DistinctBy(f => f.Path).SelectMany(f => NuGetSources.OfSettings(f.Text).Select(s => (s.Host, s.Line, f.Path)));
        var named = projects.SelectMany(f => NuGetSources.OfProjectFile(f.Text).Select(s => (s.Host, s.Line, f.Path)));

        foreach (var (host, line, path) in settings.Concat(named).DistinctBy(s => s.Host).Take(NodeBuildInspector.MaxRegistries))
            context.AddFinding(new PackageFinding { Key = PackageFindingKeys.PrivateRegistry, Value = PackageInspectionContext.Cap(host), Source = new PackageFindingSource { File = path, Line = line }, Confidence = FindingConfidence.High, NeedsPerson = true });
    }
}
