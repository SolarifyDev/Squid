using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.AppDockerfiles;

/// <summary>Its rules are <see cref="AppDockerfileRules"/> and <see cref="DockerfileSecrets"/>. No problem repeats a word of the text.</summary>
public sealed class AppDockerfileCheck : IAppDockerfileCheck
{
    private const char ByteOrderMark = '\uFEFF';

    public AppDockerfile Check(string text)
    {
        var normalised = Normalise(text);

        if (ProblemOfTheWhole(normalised) is { } whole) return Result(normalised, null, [whole]);

        var lines = DockerfileReader.Read(normalised);
        var stages = DockerfileStages.Of(lines.Instructions);
        var problems = ProblemsOf(normalised, lines, stages).DistinctBy(p => (p.Line, p.Problem)).OrderBy(p => p.Line ?? int.MaxValue).Take(AppDockerfileRules.MaxProblems).ToList();

        return Result(normalised, stages, problems);
    }

    // The SHA-256 a person accepts must not depend on the editor.
    private static string Normalise(string text) => (text ?? string.Empty).TrimStart(ByteOrderMark).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static AppDockerfile Result(string text, DockerfileStages stages, IReadOnlyList<AppDockerfileProblem> problems) => new()
    {
        Text = text,
        Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant(),
        Ports = stages?.Ports ?? [],
        StartsAsItsImageDoes = stages is { HasCommand: false },
        Problems = problems
    };

    private static AppDockerfileProblem ProblemOfTheWhole(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new AppDockerfileProblem(null, "The Dockerfile is empty.", "Begin with FROM and an image.");

        if (Encoding.UTF8.GetByteCount(text) <= AppDockerfileRules.MaxBytes) return null;

        return new AppDockerfileProblem(null, $"The Dockerfile is longer than {AppDockerfileRules.MaxBytes / 1024} KB.", "Shorten it: move long commands into a script of the project and run that.");
    }

    private static IEnumerable<AppDockerfileProblem> ProblemsOf(string text, DockerfileLines lines, DockerfileStages stages)
    {
        return HiddenCharacters(text)
            .Concat(lines.Comments.SelectMany(OfComment))
            .Concat(lines.DoubtfulEnds.Select(l => new AppDockerfileProblem(l, "The line ends in two backslashes, which is easily read in two ways.", "End it in one backslash to go on in the next line, or in none.")))
            .Concat(lines.Instructions.SelectMany(OfInstruction))
            .Concat(stages.Problems);
    }

    // A person approves what they see, so everything that is there has to be seen.
    private static IEnumerable<AppDockerfileProblem> HiddenCharacters(string text)
    {
        return text.Split('\n').Select((line, i) => (Line: i + 1, Hidden: HasHidden(line))).Where(l => l.Hidden).Select(l => new AppDockerfileProblem(l.Line, "The line has a character in it that cannot be seen, or that changes how the line is shown.", "Type the line again."));
    }

    private static bool HasHidden(string line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] is ' ' or '\t') continue;

            var isPair = char.IsSurrogatePair(line, i);
            var category = isPair ? CharUnicodeInfo.GetUnicodeCategory(line, i) : CharUnicodeInfo.GetUnicodeCategory(line[i]);

            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) return true;

            if (isPair) i++;
        }

        return false;
    }

    private static IEnumerable<AppDockerfileProblem> OfComment(DockerfileComment comment)
    {
        if (comment.BeforeEverything && AppDockerfileRules.Directive.IsMatch(comment.Text))
            yield return new AppDockerfileProblem(comment.Line, "The comment is an order to Docker and changes how the other lines are read.", "Remove the line.");

        if (DockerfileSecrets.IsIn(comment.Text)) yield return Secret(comment.Line);
    }

    private static IEnumerable<AppDockerfileProblem> OfInstruction(DockerfileInstruction instruction)
    {
        if (DockerfileSecrets.IsIn(instruction)) yield return Secret(instruction.Line);

        if (AppDockerfileRules.Instead.TryGetValue(instruction.Name, out var instead))
        {
            yield return new AppDockerfileProblem(instruction.Line, $"{instruction.Name} cannot be used here.", instead);
            yield break;
        }

        if (!AppDockerfileRules.Flags.TryGetValue(instruction.Name, out var allowed))
        {
            yield return new AppDockerfileProblem(instruction.Line, "The line does not begin with an instruction Squid knows.", $"Begin it with one of these: {string.Join(", ", AppDockerfileRules.Flags.Keys)}. A line that goes on from the one before needs a backslash at the end of that one.");
            yield break;
        }

        if (instruction.Arguments.Contains("<<", StringComparison.Ordinal))
            yield return new AppDockerfileProblem(instruction.Line, "Text between << and an end mark cannot be used here.", "Join the commands with &&, or put them into a script of the project and run that.");

        foreach (var flag in instruction.Flags)
            if (ProblemOfFlag(instruction, allowed, flag) is { } problem) yield return problem;
    }

    private static AppDockerfileProblem Secret(int line) => new(line, "Something in the instruction that begins here looks like a secret. It would be kept with every version and stay in the image.", "Take it out and give it to the app as a variable. Where the build only needs any value, write one that has no password in it.");

    // A quote, a backslash or a variable would be another flag to Docker than the one that is read here.
    private static AppDockerfileProblem ProblemOfFlag(DockerfileInstruction instruction, string[] allowed, string flag)
    {
        var name = flag[2..].Split('=')[0];
        var value = flag.Contains('=') ? flag[(flag.IndexOf('=') + 1)..] : null;

        if (!allowed.Contains(name) || flag.IndexOfAny(['"', '\'', '\\']) >= 0)
            return new AppDockerfileProblem(instruction.Line, $"{instruction.Name} has an option that cannot be used here.", allowed.Length == 0 ? "Remove the option." : $"Remove it, or use one of these, without quotes: {string.Join(", ", allowed.Select(a => $"--{a}"))}.");

        if (name == "mount" && !IsCache(value))
            return new AppDockerfileProblem(instruction.Line, "RUN mounts something other than a cache.", "Remove --mount, or write it as --mount=type=cache,target=/folder. A secret is given to the app as a variable.");

        if (name == "platform" && !AppDockerfileRules.Platform.IsMatch(value ?? string.Empty))
            return new AppDockerfileProblem(instruction.Line, "The platform is not written out.", "Remove --platform, or name one, such as --platform=linux/amd64.");

        return null;
    }

    // Without a type Docker mounts files, and of two types it takes the last.
    private static bool IsCache(string mount)
    {
        var keys = (mount ?? string.Empty).Split(',').Select(p => p.Split('=', 2)).Select(p => (Name: p[0].ToLowerInvariant(), Value: p.Length > 1 ? p[1] : null)).ToList();

        return keys.Count(k => k.Name == "type") == 1 && keys.Single(k => k.Name == "type").Value == "cache" && keys.All(k => AppDockerfileRules.CacheMountKeys.Contains(k.Name));
    }
}
