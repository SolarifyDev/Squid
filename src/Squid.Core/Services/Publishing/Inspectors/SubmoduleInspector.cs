using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors;

/// <summary>The Git submodules a project names whose files are not in the package: an archive from a Git host never holds them. Their addresses are not reported, as one may carry a password.</summary>
public sealed class SubmoduleInspector : IPackageInspector
{
    public const int MaxSubmodules = 10;

    // Each one is looked for among all the names of the package.
    private const int MaxLooked = 200;

    private const string FileName = ".gitmodules";

    private static readonly Regex PathLine = StackRules.Pattern(@"^\s*path\s*=\s*""?(?<path>[^""]+?)""?\s*$");

    public IReadOnlyCollection<string> FilesToRead => [FileName];

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        foreach (var file in context.TextsOf(FileName))
            foreach (var (match, line) in ManifestReader.Matches(PathLine, file.Text).Take(MaxLooked).Where(m => !HasFiles(context, PathOf(m.Match))).Take(MaxSubmodules))
                context.AddFinding(new PackageFinding { Key = PackageFindingKeys.SubmoduleMissing, Value = PackageInspectionContext.Cap(PathOf(match)), Source = new PackageFindingSource { File = FileName, Line = line }, Confidence = Confidence(context), NeedsPerson = true });

        return Task.CompletedTask;
    }

    private static string PathOf(Match match) => match.Groups["path"].Value.TrimEnd('/');

    private static bool HasFiles(PackageInspectionContext context, string path) => context.RelativeFiles().Any(f => f.StartsWith(path + "/", StringComparison.Ordinal));

    // Of a very large package only the first names are known, so the files may be among the others.
    private static FindingConfidence Confidence(PackageInspectionContext context) => context.Facts.Is(PackageFactKeys.FilesTruncated) ? FindingConfidence.Low : FindingConfidence.High;
}
