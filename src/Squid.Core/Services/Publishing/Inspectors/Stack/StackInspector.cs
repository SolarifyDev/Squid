using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Stack;

/// <summary>What the project is made with: its language and the version it wants, its package manager, frameworks, the services it talks to and how it changes its database. The rules are in <see cref="StackRules"/>.</summary>
public sealed class StackInspector : IPackageInspector
{
    public IReadOnlyCollection<string> FilesToProbe { get; } = StackRules.Files.Select(r => r.File).ToArray();

    public IReadOnlyCollection<string> FilesToRead { get; } = StackRules.Manifests.Select(r => r.File).Concat(StackRules.Versions.Select(r => r.File)).Distinct().ToArray();

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        var manifests = StackRules.Manifests.SelectMany(rule => context.TextsOf(rule.File).Select(file => new Manifest(rule, file))).ToList();

        var findings = Languages(manifests).Concat(Versions(context, manifests)).Concat(Files(context)).Concat(Dependencies(manifests));

        // Said once each, from the first place that says it.
        foreach (var finding in findings.DistinctBy(f => (f.Key, f.Value))) context.AddFinding(finding);

        return Task.CompletedTask;
    }

    private static IEnumerable<PackageFinding> Languages(List<Manifest> manifests) => manifests.Select(m => Finding(PackageFindingKeys.Language, m.Rule.Language, m.File.Path, null, FindingConfidence.High));

    // Only for a language the project has: a left-over .nvmrc does not make it a Node project.
    private static IEnumerable<PackageFinding> Versions(PackageInspectionContext context, List<Manifest> manifests)
    {
        var languages = manifests.Select(m => m.Rule.Language).ToHashSet(StringComparer.Ordinal);

        return StackRules.Versions.Where(r => languages.Contains(r.Language)).GroupBy(r => r.Language).Select(rules => rules.SelectMany(r => VersionsIn(context, r)).FirstOrDefault()).Where(f => f != null);
    }

    private static IEnumerable<PackageFinding> VersionsIn(PackageInspectionContext context, VersionRule rule)
    {
        return context.TextsOf(rule.File).SelectMany(file => ManifestReader.Matches(rule.Version, file.Text).Select(m => Finding(PackageFindingKeys.LanguageVersion(rule.Language), m.Match.Groups["version"].Value, file.Path, m.Line, FindingConfidence.High)));
    }

    private static IEnumerable<PackageFinding> Files(PackageInspectionContext context) => StackRules.Files.Where(r => context.HasFile(r.File)).Select(r => Finding(r.Key, r.Value, r.File, null, FindingConfidence.High));

    private static IEnumerable<PackageFinding> Dependencies(List<Manifest> manifests)
    {
        var used = manifests.SelectMany(m => m.Rule.Read(m.File.Text).Select(d => (m.Rule.Language, m.File.Path, Dependency: d))).DistinctBy(d => (d.Language, d.Dependency.Name)).ToList();

        return StackRules.Dependencies.SelectMany(rule => used.Where(d => d.Language == rule.Language && rule.Name.IsMatch(d.Dependency.Name)).Take(1).Select(d => Finding(rule.Key, rule.Value, d.Path, d.Dependency.Line, ConfidenceOf(rule.Key))));
    }

    // A library for a database can be there without being used, so that is less sure than a framework.
    private static FindingConfidence ConfidenceOf(string key) => key == PackageFindingKeys.Framework ? FindingConfidence.High : FindingConfidence.Medium;

    private static PackageFinding Finding(string key, string value, string file, int? line, FindingConfidence confidence)
    {
        return new PackageFinding { Key = key, Value = value, Source = new PackageFindingSource { File = PackageInspectionContext.Cap(file), Line = line }, Confidence = confidence, NeedsPerson = key is PackageFindingKeys.Service or PackageFindingKeys.Migrations };
    }

    private sealed record Manifest(ManifestRule Rule, PackageTextFile File);
}
