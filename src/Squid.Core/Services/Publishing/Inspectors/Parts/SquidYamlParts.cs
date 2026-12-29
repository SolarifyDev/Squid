using System.Globalization;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;
using YamlDotNet.Core;

namespace Squid.Core.Services.Publishing.Inspectors.Parts;

/// <summary>What the author wrote under <c>parts</c> in <c>squid.yaml</c>: the parts by name, or in one sentence what is wrong with them. Both null when nothing is written there.</summary>
internal sealed record WrittenParts(List<PackagePart> Parts, string Error);

/// <summary>
/// Reads the parts the author lists: <c>parts: { worker: { dockerfile: …, folder: …, stage: …, command: …, port: …, public: …, health: { path: … }, variables: { NAME: value } } }</c>. All of them are optional.
/// Nothing is guessed: with a mistake in one, none is taken.
/// </summary>
internal static class SquidYamlParts
{
    public const string FileName = "squid.yaml";

    private const string Section = "parts";
    private const string Settings = "dockerfile, folder, stage, command, port, public, health.path and variables";

    private static readonly WrittenParts Nothing = new(null, null);

    public static WrittenParts Of(PackageInspectionContext context)
    {
        if (context.TextsOf(FileName).FirstOrDefault() is not { } file) return Nothing;

        try
        {
            var parts = new Dictionary<string, PackagePart>(StringComparer.Ordinal);

            foreach (var scalar in YamlScalars.Walk(file.Text, FileName).Where(s => s.Path[0] == Section)) Take(parts, scalar);

            if (parts.Count == 0) return Nothing;

            foreach (var part in parts.Values) Complete(context, part);

            return new WrittenParts([.. parts.Values], null);
        }
        catch (WrittenPartsException ex)
        {
            return new WrittenParts(null, ex.Message);
        }
        // SquidYamlInspector says so already.
        catch (Exception ex) when (ex is YamlException or YamlLimitException)
        {
            return Nothing;
        }
    }

    private static void Take(Dictionary<string, PackagePart> parts, YamlScalar scalar)
    {
        if (scalar.Path.Count == 1 || scalar.InList || scalar.IsAlias)
            throw new WrittenPartsException($"'{string.Join('.', scalar.Path)}' (line {scalar.Line}) has to be written out as settings by the name of each part");

        var part = PartOf(parts, scalar);

        if (scalar.Path.Count > 2) Set(part, string.Join('.', scalar.Path.Skip(2)), scalar);
        else if (scalar.Value.Length > 0)
            throw new WrittenPartsException($"the part '{part.Name}' (line {scalar.Line}) has to be a list of settings: {Settings}");
    }

    private static PackagePart PartOf(Dictionary<string, PackagePart> parts, YamlScalar scalar)
    {
        var name = scalar.Path[1];

        if (parts.TryGetValue(name, out var part)) return part;

        if (!PartName.IsValid(name))
            throw new WrittenPartsException($"'{PackageInspectionContext.Cap(name)}' (line {scalar.Line}) cannot be the name of a part. Use lower case letters, digits and dashes, a letter first, at most {PackagePart.MaxNameLength}");

        if (parts.Count == PartsInspector.MaxParts)
            throw new WrittenPartsException($"there are more than {PartsInspector.MaxParts} parts");

        parts.Add(name, part = new PackagePart { Name = name, Source = new PackageFindingSource { File = FileName, Line = scalar.Line }, Confidence = FindingConfidence.High });

        return part;
    }

    private static void Set(PackagePart part, string setting, YamlScalar scalar)
    {
        switch (setting)
        {
            case "dockerfile":
                part.Dockerfile = InProject(part, setting, scalar);
                break;
            case "folder":
                part.Folder = InProject(part, setting, scalar);
                break;
            case "stage":
                part.Stage = PackageInspectionContext.Cap(scalar.Value);
                break;
            case "command":
                part.CommandLeftOut = !StartCommand.CanBeShown(scalar.Value);
                part.Command = part.CommandLeftOut ? null : scalar.Value;
                break;
            case "port":
                part.Port = int.TryParse(scalar.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535 ? port : throw Wrong(part, setting, scalar, "is not a port from 1 to 65535");
                break;
            case "public":
                part.Public = scalar.Value switch { "true" => true, "false" => false, _ => throw Wrong(part, setting, scalar, "has to be true or false") };
                break;
            case "health.path":
                part.HealthPath = PackageInspectionContext.Cap(scalar.Value);
                break;
            default:
                if (scalar.Path is not [_, _, "variables", var variable]) throw Wrong(part, PackageInspectionContext.Cap(setting), scalar, $"is not a setting of a part. There are {Settings}");

                (part.Variables ??= []).Add(VariableClassifier.Classify(new ExampleVariable(variable, scalar.Value, scalar.Line), FileName));
                break;
        }
    }

    private static string InProject(PackagePart part, string setting, YamlScalar scalar) => PackagePath.Join(string.Empty, scalar.Value) ?? throw Wrong(part, setting, scalar, "has to be a path inside the project");

    // Without a Dockerfile of its own it is built with the project's.
    private static void Complete(PackageInspectionContext context, PackagePart part)
    {
        if (part.Dockerfile != null && !ProjectDockerfiles.MayBeThere(context, part.Dockerfile))
            throw new WrittenPartsException($"the part '{part.Name}' names the Dockerfile '{PackageInspectionContext.Cap(part.Dockerfile)}', which is not in the project");

        if (part.Dockerfile == null && context.HasFile(ProjectDockerfiles.AtTheTop)) part.Dockerfile = ProjectDockerfiles.AtTheTop;

        part.NeedsPerson = part.CommandLeftOut;
    }

    private static WrittenPartsException Wrong(PackagePart part, string setting, YamlScalar scalar, string what) => new($"'{setting}' of the part '{part.Name}' (line {scalar.Line}) {what}");

    private sealed class WrittenPartsException(string message) : Exception(message);
}
