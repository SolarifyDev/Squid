using System.Text.RegularExpressions;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Inspectors.Parts;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Parts;

/// <summary>Whether a list of parts can be an app, whatever recipe runs it. Every refusal says what to do instead.</summary>
internal static class AppPartRules
{
    /// <summary>The field of the request that every refusal here names.</summary>
    public const string Field = "parts";

    private const int MaxPathLength = 200;

    private static readonly Regex StageName = StackRules.Pattern(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z");

    /// <summary>The parts as they are stored: paths without needless dots, and what was left empty is not there.</summary>
    public static List<AppPart> Checked(IReadOnlyList<AppPart> given)
    {
        if (given.Any(p => p == null)) throw Refused("one of the parts is empty. Take it out");
        if (given.Count == 1) throw Refused("an app with one program has no parts. Give an empty list to publish it as one, or leave the parts out");
        if (given.Count > PartsInspector.MaxParts) throw Refused($"an app has at most {PartsInspector.MaxParts} parts. Upload the others as another app");

        foreach (var part in given) EnsureNamed(part);

        if (given.GroupBy(p => p.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice) throw Refused($"two parts are named '{twice.Key}'. Give each its own name");

        EnsureOneIsPublic(given);

        return given.Select(Checked).ToList();
    }

    private static void EnsureNamed(AppPart part)
    {
        if (part.Name == null || !PartName.IsValid(part.Name))
            throw Refused($"'{PackageInspectionContext.Cap(part.Name ?? string.Empty)}' cannot be the name of a part. Use lower case letters, digits and dashes, a letter first, at most {PackagePart.MaxNameLength} characters");
    }

    private static void EnsureOneIsPublic(IReadOnlyList<AppPart> given)
    {
        var open = given.Where(p => p.Public).Select(p => p.Name).ToList();

        if (open.Count == 0) throw Refused("no part is public, and Squid cannot yet publish an app that nobody opens. Make the part public that answers web requests");
        if (open.Count > 1) throw Refused($"{string.Join(" and ", open)} are public, and only one part can be. Choose the one people open; the others are reached by it under their names");
    }

    private static AppPart Checked(AppPart part)
    {
        if (part.Port is < 1 or > 65535) throw Refused(part, "port", "is not a port from 1 to 65535");

        return part with
        {
            Dockerfile = InProject(part, "dockerfile", part.Dockerfile),
            Folder = InProject(part, "folder", part.Folder),
            Stage = Stage(part),
            Command = Command(part),
            HealthPath = HealthPath(part)
        };
    }

    private static string InProject(AppPart part, string setting, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        var inside = path.Length > MaxPathLength || PersonText.HasHiddenCharacters(path) ? null : PackagePath.Join(string.Empty, path.Trim());

        return inside ?? throw Refused(part, setting, "has to be a path inside the project, such as api/Dockerfile");
    }

    private static string Stage(AppPart part)
    {
        if (string.IsNullOrWhiteSpace(part.Stage)) return null;

        return StageName.IsMatch(part.Stage.Trim()) ? part.Stage.Trim() : throw Refused(part, "stage", "has to be the name after AS in the Dockerfile");
    }

    private static string Command(AppPart part)
    {
        if (string.IsNullOrWhiteSpace(part.Command)) return null;

        // Whoever approves a plan has to read the whole command as it runs.
        return StartCommand.CanBeShown(part.Command) && !PersonText.HasHiddenCharacters(part.Command) ? part.Command.Trim() : throw Refused(part, "command", "is too long, has a line break or an invisible character, or has something in it that looks like a secret. Give a secret as a variable, and name the variable in the command");
    }

    private static string HealthPath(AppPart part)
    {
        var path = part.HealthPath?.Trim();

        if (string.IsNullOrEmpty(path)) return null;

        if (path.Length > MaxPathLength || path.Any(char.IsWhiteSpace) || PersonText.HasHiddenCharacters(path)) throw Refused(part, "healthPath", "has to be the path of a page, such as /healthz");

        return path.StartsWith('/') ? path : "/" + path;
    }

    private static RecipeInputInvalidException Refused(AppPart part, string setting, string what) => Refused($"'{setting}' of the part '{part.Name}' {what}");

    public static RecipeInputInvalidException Refused(string reason) => new(Field, reason);
}
