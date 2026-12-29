using System.Globalization;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Parts;

/// <summary>
/// Which programs a project runs as, when it has several, and its Dockerfiles with names of their own. One source says it, the surest there is: <c>squid.yaml</c>, else the Compose file, else the Dockerfiles, else the <c>Procfile</c>.
/// Nothing is published differently for it. What decides the role of a program in its own code is not guessed.
/// </summary>
public sealed class PartsInspector : IPackageInspector
{
    public const int MaxParts = 10;

    private const int MaxDockerfiles = 100;

    // Heroku runs this one once for every version. It is no program that stays up.
    private const string RunOnce = "release";
    private const string OpenProcess = "web";

    public IReadOnlyCollection<string> FilesToRead { get; } = [.. ProjectDockerfiles.FilesToRead, .. FileMarkerInspector.ComposeFileNames, ProcfileInspector.FileName, SquidYamlParts.FileName];

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        var dockerfiles = ProjectDockerfiles.Of(context);

        RecordFiles(context);
        RecordNamed(context, dockerfiles);
        RecordBases(context, dockerfiles);
        RecordParts(context, dockerfiles);

        return Task.CompletedTask;
    }

    // Some of them would look like all of them.
    private static void RecordFiles(PackageInspectionContext context)
    {
        if (context.Facts.Is(PackageFactKeys.FilesTruncated)) return;

        var files = context.RelativeFiles().Where(f => f[(f.LastIndexOf('/') + 1)..].Contains(ProjectDockerfiles.AtTheTop, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).Take(MaxDockerfiles + 1).ToList();

        if (files.Count is > 0 and <= MaxDockerfiles) context.Facts.Dockerfiles = files;
    }

    private static void RecordNamed(PackageInspectionContext context, IReadOnlyList<ProjectDockerfile> dockerfiles)
    {
        // As for one in a folder: with one at the top, or a single other one, there is nothing to choose.
        var choice = dockerfiles.Count(d => !d.IsBase) > 1 && !context.HasFile(ProjectDockerfiles.AtTheTop);

        foreach (var file in dockerfiles.Where(d => d.HasNameOfItsOwn && !d.IsBase)) context.AddFinding(Finding(PackageFindingKeys.DockerfileNamed, file.Path, file.Path, null, FindingConfidence.High, choice));
    }

    private static void RecordBases(PackageInspectionContext context, IReadOnlyList<ProjectDockerfile> dockerfiles)
    {
        var bases = dockerfiles.Where(d => d.IsBase).ToList();

        foreach (var file in bases) context.AddFinding(Finding(PackageFindingKeys.DockerfileBase, file.Path, file.BaseBecauseOf!.Value.File, file.BaseBecauseOf.Value.Line, FindingConfidence.Medium, false));

        var used = dockerfiles.Where(d => !d.IsBase).SelectMany(d => d.Images.Where(i => bases.Exists(b => ProjectDockerfiles.Makes(b, i))).Select(i => (d.Path, Image: i))).DistinctBy(u => u.Image.Name);

        foreach (var (path, image) in used) context.AddFinding(Finding(PackageFindingKeys.BaseImage, image.Name, path, image.Line, FindingConfidence.Medium, true));
    }

    private static void RecordParts(PackageInspectionContext context, IReadOnlyList<ProjectDockerfile> dockerfiles)
    {
        var written = SquidYamlParts.Of(context);

        if (written.Error != null) context.Set(PackageFactKeys.SquidPartsError, written.Error);

        if ((written.Error != null ? null : written.Parts ?? Several(ComposeParts.Of(context)) ?? Several(FromDockerfiles(dockerfiles)) ?? Several(FromProcfile(context))) is not { } parts) return;

        if (parts.Count > MaxParts) context.AddFinding(Finding(PackageFindingKeys.PartsTruncated, parts.Count.ToString(CultureInfo.InvariantCulture), parts[MaxParts].Source.File, parts[MaxParts].Source.Line, FindingConfidence.High, false));

        var kept = parts.Take(MaxParts).ToList();

        PartName.MakeUnique(kept);
        SettlePort(context, kept);
        context.SetParts(kept);
    }

    // Only the public part is told a port. A part's own list in squid.yaml names PORT as well as any other file does.
    private static void SettlePort(PackageInspectionContext context, List<PackagePart> parts)
    {
        if (parts.Any(p => p.Variables?.Exists(v => v.Name == PortInspector.Name) == true)) context.SetTrue(PackageFactKeys.PortNamed);

        foreach (var part in parts) GivenBySquid.KeepOnly(part.Variables, part.Public == true ? GivenBySquid.ToItsOwnDockerfile : []);
    }

    // One program is an app as every other.
    private static List<PackagePart> Several(List<PackagePart> parts) => parts.Count > 1 ? parts : null;

    private static List<PackagePart> FromDockerfiles(IReadOnlyList<ProjectDockerfile> dockerfiles) => dockerfiles.Where(d => !d.IsBase && !d.IsVariant).Select(d => new PackagePart
    {
        Name = PartName.From(d.Words),
        Dockerfile = PackageInspectionContext.Cap(d.Path),
        Port = d.Port,
        Source = new PackageFindingSource { File = PackageInspectionContext.Cap(d.Path) },
        Confidence = FindingConfidence.Medium
    }).ToList();

    private static List<PackagePart> FromProcfile(PackageInspectionContext context) => ProcfileInspector.ProcessesOf(context).Where(p => p.Name != RunOnce).Select(p => new PackagePart
    {
        Name = PartName.From(p.Name),
        Dockerfile = context.HasFile(ProjectDockerfiles.AtTheTop) ? ProjectDockerfiles.AtTheTop : null,
        Command = StartCommand.CanBeShown(p.Command) ? p.Command : null,
        CommandLeftOut = !StartCommand.CanBeShown(p.Command),
        Public = p.Name == OpenProcess,
        Source = new PackageFindingSource { File = ProcfileInspector.FileName, Line = p.Line },
        Confidence = FindingConfidence.High,
        NeedsPerson = !StartCommand.CanBeShown(p.Command)
    }).ToList();

    private static PackageFinding Finding(string key, string value, string file, int? line, FindingConfidence confidence, bool needsPerson)
    {
        return new PackageFinding { Key = key, Value = PackageInspectionContext.Cap(value), Source = new PackageFindingSource { File = PackageInspectionContext.Cap(file), Line = line }, Confidence = confidence, NeedsPerson = needsPerson };
    }
}
