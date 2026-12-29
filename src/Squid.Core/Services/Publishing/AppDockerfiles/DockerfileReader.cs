using System.Text;
using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing.AppDockerfiles;

/// <summary>One instruction with its continued lines joined, and the line (from 1) it begins at. The name is in capitals.</summary>
internal sealed record DockerfileInstruction(int Line, string Name, IReadOnlyList<string> Flags, string Arguments);

/// <summary>A comment, or what else Docker leaves out.</summary>
internal sealed record DockerfileComment(int Line, string Text, bool BeforeEverything);

internal sealed record DockerfileLines(IReadOnlyList<DockerfileInstruction> Instructions, IReadOnlyList<DockerfileComment> Comments, IReadOnlyList<int> DoubtfulEnds);

/// <summary>
/// Reads a Dockerfile as Docker's own reader does: a line that ends in a backslash, also with blanks after it, goes on in the next one, and comments and empty lines in between are left out.
/// It knows neither another escape character nor here-documents; <see cref="AppDockerfileRules"/> refuses a text that uses them, so nothing is ever read in another way than Docker reads it.
/// </summary>
internal static class DockerfileReader
{
    private static readonly char[] Blanks = [' ', '\t'];

    private static readonly Regex GoesOn = new(@"(?:^|[^\\])\\[ \t]*\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // Two backslashes at the end: Docker does not go on there, which is easy to read wrongly.
    private static readonly Regex EndsDoubtfully = new(@"\\\\[ \t]*\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static DockerfileLines Read(string text)
    {
        var instructions = new List<DockerfileInstruction>();
        var comments = new List<DockerfileComment>();
        var doubtful = new List<int>();
        var lines = text.Split('\n');
        var joined = new StringBuilder();
        var begin = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart(Blanks);

            if (trimmed.StartsWith('#')) comments.Add(new DockerfileComment(i + 1, trimmed, instructions.Count == 0 && begin == 0));
            if (trimmed.StartsWith('#') || trimmed.Length == 0) continue;

            if (begin == 0) (begin, line) = (i + 1, trimmed);
            if (EndsDoubtfully.IsMatch(line)) doubtful.Add(i + 1);

            var goesOn = GoesOn.IsMatch(line);

            joined.Append(goesOn ? line.TrimEnd(Blanks)[..^1] : line);

            if (goesOn) continue;

            instructions.Add(InstructionOf(begin, joined.ToString()));
            joined.Clear();
            begin = 0;
        }

        if (begin > 0) instructions.Add(InstructionOf(begin, joined.ToString()));

        return new DockerfileLines(instructions, comments, doubtful);
    }

    private static DockerfileInstruction InstructionOf(int line, string text)
    {
        var (name, rest) = NextWord(text.Trim(Blanks));
        var flags = new List<string>();

        while (rest.StartsWith("--", StringComparison.Ordinal))
        {
            (var flag, rest) = NextWord(rest);
            flags.Add(flag);
        }

        return new DockerfileInstruction(line, name.ToUpperInvariant(), flags, rest);
    }

    private static (string Word, string After) NextWord(string text)
    {
        var end = text.IndexOfAny(Blanks);

        return end < 0 ? (text, string.Empty) : (text[..end], text[end..].Trim(Blanks));
    }
}
