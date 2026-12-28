using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Compose;

/// <summary>What a Compose file says about the parts of the project: which are built from the package, and which are a database or another known service.</summary>
public sealed class ComposeInspector : IPackageInspector
{
    // The last part of an image's name, without registry, organisation and tag.
    private static readonly Regex ImageName = StackRules.Pattern(@"(?:^|/)(?<name>[a-z0-9._-]+)(?::[^/]*)?(?:@.*)?\z");

    private static readonly Dictionary<string, string> KnownImages = new(StringComparer.Ordinal)
    {
        ["postgres"] = "postgresql",
        ["postgresql"] = "postgresql",
        ["pgvector"] = "postgresql",
        ["postgis"] = "postgresql",
        ["mysql"] = "mysql",
        ["mariadb"] = "mysql",
        ["mongo"] = "mongodb",
        ["redis"] = "redis",
        ["valkey"] = "redis",
        ["rabbitmq"] = "rabbitmq",
        ["minio"] = "s3"
    };

    public IReadOnlyCollection<string> FilesToRead => FileMarkerInspector.ComposeFileNames;

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        if (ComposeFile.Of(context) is not { } compose) return Task.CompletedTask;

        var built = compose.Services.Where(s => s.BuildFolder != null).ToList();

        foreach (var service in built) context.AddFinding(Finding(compose, PackageFindingKeys.ComposeBuild, service.Name, service.Line, needsPerson: built.Count > 1));

        foreach (var service in compose.Services.Except(built)) AddKnown(context, compose, service);

        if (compose.Broken) context.AddFinding(Finding(compose, PackageFindingKeys.ComposeBroken, null, null, needsPerson: true));

        return Task.CompletedTask;
    }

    private static void AddKnown(PackageInspectionContext context, ComposeFile compose, ComposeService service)
    {
        var match = ImageName.Match(service.Image ?? string.Empty);

        if (match.Success && KnownImages.TryGetValue(match.Groups["name"].Value, out var known)) context.AddFinding(Finding(compose, PackageFindingKeys.ComposeService, known, service.ImageLine, needsPerson: true));
    }

    private static PackageFinding Finding(ComposeFile compose, string key, string value, int? line, bool needsPerson)
    {
        return new PackageFinding { Key = key, Value = value == null ? null : PackageInspectionContext.Cap(value), Source = new PackageFindingSource { File = compose.Path, Line = line }, Confidence = FindingConfidence.High, NeedsPerson = needsPerson };
    }
}
