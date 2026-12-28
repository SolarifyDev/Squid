using System.Text;
using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing.Parts;

/// <summary>
/// A part's command, written in one line, as the words its container is started with. Quotes and backslashes mean what they mean to a shell. A command that needs a shell (it joins programs, sends their output somewhere, names a
/// variable or begins by setting one) is given to the <c>sh</c> of the image as it is written.
/// </summary>
internal static partial class CommandWords
{
    private const string NeedsShell = "&|;<>$";
    private const string EscapedInDoubleQuotes = "\"\\";

    /// <summary>Null when a quote is not closed: what was meant is not known.</summary>
    public static IReadOnlyList<string> Of(string command)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var started = false;
        char? quote = null;

        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];

            if (quote != '\'' && c == '\\' && i + 1 < command.Length && (quote == null || EscapedInDoubleQuotes.Contains(command[i + 1])))
            {
                word.Append(command[++i]);
                started = true;
            }
            else if (c == quote) quote = null;
            else if (quote == null && (c == '"' || c == '\''))
            {
                quote = c;
                started = true;
            }
            else if (quote == null && char.IsWhiteSpace(c)) Finish();
            else
            {
                word.Append(c);
                started = true;
            }
        }

        Finish();

        if (quote != null) return null;

        return command.IndexOfAny(NeedsShell.ToCharArray()) >= 0 || SetsAVariable().IsMatch(command) ? ["sh", "-c", command] : words;

        void Finish()
        {
            if (started) words.Add(word.ToString());

            word.Clear();
            started = false;
        }
    }

    [GeneratedRegex(@"^\s*[A-Za-z_][A-Za-z0-9_]*=")]
    private static partial Regex SetsAVariable();
}
