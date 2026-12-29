using System.Text.Json;
using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors;

/// <summary>A line that says the app writes files, and the folder it writes to when that is known: relative to the project, or null.</summary>
internal sealed record WrittenFilesRule(string File, Regex Line, string Folder);

/// <summary>Signs that the app writes files while it runs. They would go with its container, so somebody has to say whether they are to be kept.</summary>
public sealed class WrittenFilesInspector : IPackageInspector
{
    public const int MaxFolders = 10;

    private const string Dockerfile = "Dockerfile";

    // Support for one more framework is one more line. A library for SQLite is not here: it is a service, and says the same.
    private static readonly WrittenFilesRule[] Rules =
    [
        new("composer.json", StackRules.Pattern(@"""laravel/framework""\s*:"), "storage/app"),
        new("config/storage.yml", StackRules.Pattern(@"^\s*service\s*:\s*[""']?Disk\b"), "storage"),
        new("*/settings.py", StackRules.Pattern(@"^\s*MEDIA_ROOT\s*="), null),
        new("*/settings.py", StackRules.Pattern(@"^[^#]*django\.db\.backends\.sqlite3"), null),
        new("prisma/schema.prisma", StackRules.Pattern(@"^\s*provider\s*=\s*""sqlite"""), null)
    ];

    private static readonly Regex VolumeLine = StackRules.Pattern(@"^\s*VOLUME\s+(?<folders>\S.*?)\s*$", RegexOptions.IgnoreCase);
    private static readonly Regex Folder = StackRules.Pattern(@"^(?:/[A-Za-z0-9._-]{1,100}){1,8}/?\z");

    public IReadOnlyCollection<string> FilesToRead { get; } = [Dockerfile, .. Rules.Select(r => r.File).Distinct()];

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        foreach (var finding in Volumes(context).Take(MaxFolders).Concat(Rules.SelectMany(r => Matching(context, r)))) context.AddFinding(finding);

        return Task.CompletedTask;
    }

    private static IEnumerable<PackageFinding> Matching(PackageInspectionContext context, WrittenFilesRule rule)
    {
        return context.TextsOf(rule.File).SelectMany(file => ManifestReader.Matches(rule.Line, file.Text).Take(1).Select(m => Finding(rule.Folder, file.Path, m.Line)));
    }

    private static IEnumerable<PackageFinding> Volumes(PackageInspectionContext context)
    {
        return context.TextsOf(Dockerfile).SelectMany(file => ManifestReader.Matches(VolumeLine, file.Text).SelectMany(m => FoldersOf(m.Match.Groups["folders"].Value).Select(folder => Finding(folder, file.Path, m.Line))));
    }

    // VOLUME /data /logs, or VOLUME ["/data", "/logs"]. One that is no plain path (a build argument) is told without its text.
    private static IEnumerable<string> FoldersOf(string text) => (text[0] == '[' ? FromJson(text) : text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)).Select(f => f != null && Folder.IsMatch(f) && !f.Split('/').Contains("..") ? f : null).Distinct();

    private static string[] FromJson(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(text);
        }
        catch (JsonException)
        {
            return [null];
        }
    }

    private static PackageFinding Finding(string folder, string file, int line)
    {
        return new PackageFinding { Key = PackageFindingKeys.WritesFiles, Value = folder, Source = new PackageFindingSource { File = PackageInspectionContext.Cap(file), Line = line }, Confidence = FindingConfidence.Medium, NeedsPerson = true };
    }
}
