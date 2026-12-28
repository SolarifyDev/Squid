using System.Globalization;
using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Compose;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Parts;

/// <summary>The services a Compose file builds from the package, as parts. Compose is read for this and never run.</summary>
internal static class ComposeParts
{
    public const int MaxVariables = 20;

    // The port inside the container: "80", "8080:80", "127.0.0.1:8080:80/tcp", and the first of "3000-3005".
    private static readonly Regex Port = StackRules.Pattern(@"(?:^|:)(?<port>\d{1,5})(?:-\d{1,5})?(?:/tcp)?\z");

    public static List<PackagePart> Of(PackageInspectionContext context)
    {
        if (ComposeFile.Of(context) is not { Broken: false } compose) return [];

        var built = compose.Services.Where(s => s.BuildFolder != null && !s.OnlyWhenAsked && PackagePath.Join(string.Empty, s.BuildFolder) != null).ToList();

        return built.ConvertAll(s => PartOf(context, compose, s, built));
    }

    private static PackagePart PartOf(PackageInspectionContext context, ComposeFile compose, ComposeService service, IReadOnlyList<ComposeService> all)
    {
        var folder = PackagePath.Join(string.Empty, service.BuildFolder);
        var command = string.Join(' ', service.Command);
        var leftOut = service.StartNotRead || (command.Length > 0 && !StartCommand.CanBeShown(command));
        var dockerfile = DockerfileOf(context, service, folder);

        return new PackagePart
        {
            Name = PartName.From(service.Name),
            Dockerfile = dockerfile,
            Folder = PackageInspectionContext.Cap(folder),
            Stage = service.BuildStage == null ? null : PackageInspectionContext.Cap(service.BuildStage),
            Command = leftOut || command.Length == 0 ? null : command,
            CommandLeftOut = leftOut,
            Port = service.Ports.Concat(service.InnerPorts).Select(PortOf).FirstOrDefault(p => p != null),
            Public = service.Ports.Count > 0,
            Variables = WhatDiffers(service, all, compose.Path),
            Source = new PackageFindingSource { File = compose.Path, Line = service.Line },
            Confidence = FindingConfidence.High,
            NeedsPerson = leftOut || dockerfile == null
        };
    }

    private static string DockerfileOf(PackageInspectionContext context, ComposeService service, string folder)
    {
        if (service.HasDockerfileInside) return null;

        var path = PackagePath.Join(folder, service.Dockerfile ?? ProjectDockerfiles.AtTheTop);

        return path != null && ProjectDockerfiles.MayBeThere(context, path) ? PackageInspectionContext.Cap(path) : null;
    }

    private static int? PortOf(string text)
    {
        var match = Port.Match(text);

        return match.Success && int.Parse(match.Groups["port"].Value, CultureInfo.InvariantCulture) is >= 1 and <= 65535 and var port ? port : null;
    }

    // A variable every service has with the same value belongs to the app.
    private static List<PackageVariable> WhatDiffers(ComposeService service, IReadOnlyList<ComposeService> all, string file)
    {
        var own = service.Environment.Where(v => !all.All(s => s.Environment.Exists(o => o.Name == v.Name && o.Value == v.Value))).Where(v => VariableName.WordsOf(v.Name).Length > 0).DistinctBy(v => v.Name).Take(MaxVariables).Select(v => VariableClassifier.Classify(v, file)).ToList();

        return own.Count == 0 ? null : own;
    }
}
