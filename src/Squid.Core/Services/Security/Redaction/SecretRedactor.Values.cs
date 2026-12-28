using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Variables;

namespace Squid.Core.Services.Security.Redaction;

/// <summary>Finds where a value ends. It goes on to the end of the line, or of the file, where a value is not closed.</summary>
public sealed partial class SecretRedactor
{
    private static readonly Regex PlainValue = Pattern(@"\G[ \t]*(?<quote>[""']?)(?<value>[\w.\-%]*)\k<quote>(?=[ \t]*(?:[,;}\])>&]|/>|\r?\n|\z)|[ \t]+#)");

    // Only the name of where the value comes from, with no other value to fall back to.
    private static readonly Regex Reference = Pattern(@"\G(?<quote>[""'`]?)(?:\$?\$\{[A-Za-z_]\w*\}|\$\{\{[\w.\s]{1,80}\}\}|(?:process|import\.meta)\.env\.\w+|(?:process\.env|os\.environ|ENV)\[[""']\w+[""']\]|(?:os\.environ\.get|os\.getenv|System\.getenv|env|getenv|Environment\.GetEnvironmentVariable)\([""']\w+[""']\))\k<quote>");
    private static readonly Regex EndOfReference = Pattern(@"\G[ \t]*(?:[,;)}\]]|#|//|\r?\n|\z)");

    // "abc" + "def", "abc" \ 'def', and two texts next to each other. The letters are those before a text, as in b"..." and $"...".
    private static readonly Regex JoinedText = Pattern(@"\G\s*(?:\\\s*)?(?:(?:\+|\.{1,2}|&|\|\||\?\?|//[^\r\n]*)\s*)*[A-Za-z@$]{0,2}(?=[""'`])");
    private static readonly Regex TextPrefix = Pattern(@"\G[A-Za-z@$]{0,2}(?=[""'`])");

    // Behind a value, on its line: a comment, or the value taken when the first is not there. An old password is often left in either.
    private static readonly Regex Comment = Pattern(@"\G[ \t]*[,;)\]}]{0,5}[ \t]*(?=#|//|/\*|--[ \t]|<!--)");
    private static readonly Regex OtherValue = Pattern(@"\G[ \t]*(?:\|\||&&|\?|(?:or|and|xor|if|else|unless)\b)", RegexOptions.IgnoreCase);

    private static readonly Regex VariableLine = Pattern(@"^[ \t]*#?[ \t]*(?:export[ \t]+)?(?<name>[A-Za-z_][\w.\-]*)[ \t]*=[ \t]*(?<value>[^\r\n]*)", RegexOptions.Multiline);

    private readonly HashSet<int> _joinedFrom = new();
    private List<int> _lineStarts;

    /// <summary>Hides the value that begins at <paramref name="at"/>. Returns where it ends.</summary>
    private int HideValue(int at, string sign)
    {
        var start = SkipBlanks(at);

        if (IsLineEnd(start)) return HideOnNextLines(start);

        if (Reference.Match(_text, start) is { Success: true } reference)
        {
            start = reference.Index + reference.Length;

            if (EndOfReference.IsMatch(_text, start)) return HideComment(start);
        }

        return HideAt(start, sign);
    }

    private int HideAt(int start, string sign)
    {
        if (_text[start] is '{' or '[' or '(') return HideNested(start, EndOfBracket(start));

        if (TextPrefix.Match(_text, start) is { Success: true } prefix) return HideText(start + prefix.Length);

        return HideLine(start, sign.StartsWith(':'));
    }

    // The value of a name with nothing behind it: a text or a bracket on the next line, or the lines that are indented further than the name.
    private int HideOnNextLines(int lineEnd)
    {
        var next = lineEnd;

        while (next < _text.Length && char.IsWhiteSpace(_text[next])) next++;

        if (next < _text.Length && (IsQuote(_text[next]) || _text[next] is '{' or '[' or '(')) return HideAt(next, "");

        var end = EndOfIndented(lineEnd);

        return end > lineEnd ? HideNested(lineEnd, end) : lineEnd;
    }

    // To the end of the line, and of the lines it goes on in: after a backslash, or indented further under a name with a colon.
    private int HideLine(int start, bool indentedGoesOn)
    {
        var end = EndOfLine(start);

        while (end < _text.Length && IsContinued(start, end)) end = EndOfLine(end + 1);

        if (indentedGoesOn) end = EndOfIndented(end);

        Hide(start, end);

        return end;
    }

    private bool IsContinued(int start, int end)
    {
        Check();

        while (end > start && char.IsWhiteSpace(_text[end - 1])) end--;

        return end > start && _text[end - 1] == '\\';
    }

    private int HideText(int quote)
    {
        var end = EndOfText(quote);

        Hide(quote + 1, end - 1 > quote && IsQuote(_text[end - 1]) ? end - 1 : end);

        return HideJoined(end);
    }

    // What is joined to a text that ended at this place is a part of the value too. So is the rest of the line when something is done with the text.
    private int HideJoined(int at)
    {
        while (at < _text.Length && JoinedText.Match(_text, at) is { Success: true } joined)
        {
            Check();

            if (!_joinedFrom.Add(at)) return at;

            var quote = at + joined.Length;
            var end = EndOfText(quote);

            Hide(quote + 1, end - 1 > quote && IsQuote(_text[end - 1]) ? end - 1 : end);
            at = end;
        }

        if (Comment.IsMatch(_text, at)) return HideComment(at);

        var next = SkipBlanks(at);

        if (OtherValue.IsMatch(_text, at)) return HideRest(next);
        if (next >= _text.Length || IsLineEnd(next) || _text[next] is ',' or ';' or ')' or ']' or '}' or '>' or '/' or '<' or '#' or ':' or '\\' or '|' || (next > at && char.IsLetterOrDigit(_text[next]))) return at;

        return HideRest(next);
    }

    private int HideComment(int at) => Comment.Match(_text, at) is { Success: true } comment ? HideRest(comment.Index + comment.Length) : at;

    private int HideRest(int at)
    {
        var end = EndOfLine(at);

        Hide(at, end);

        return end;
    }

    // Everything under a secret name is one, but the names in there stay.
    private int HideNested(int start, int end)
    {
        var nameMayFollow = true;
        var at = start;

        while (at < end)
        {
            Check();

            var c = _text[at];

            if (c is ':' or '=') nameMayFollow = false;
            else if (c is ',' or ';' or '{' or '[' or '(' or '\n') nameMayFollow = true;

            if (char.IsWhiteSpace(c) || c is ':' or '=' or ',' or ';' or '{' or '}' or '[' or ']' or '(' or ')' || (c == '-' && at + 1 < end && _text[at + 1] == ' '))
            {
                at++;
                continue;
            }

            var next = Math.Min(IsQuote(c) ? EndOfText(at) : EndOfWord(at, end), end);

            if (!nameMayFollow || !IsFollowedByValue(next, end)) Hide(at, next);

            at = Math.Max(next, at + 1);
        }

        return end;
    }

    private int EndOfWord(int at, int end)
    {
        while (at < end && !char.IsWhiteSpace(_text[at]) && _text[at] is not (':' or '=' or ',' or ';' or '{' or '}' or '[' or ']' or '(' or ')')) at++;

        return at;
    }

    // "name": and name: do, abc== and user:password do not.
    private bool IsFollowedByValue(int at, int end)
    {
        at = SkipBlanks(at);

        return at < end && _text[at] is ':' or '=' && (at + 1 >= end || char.IsWhiteSpace(_text[at + 1]) || IsQuote(_text[at + 1]) || _text[at + 1] is '{' or '[' or '>');
    }

    // An example file is where people leave a real value by mistake. There a value only stays when it is known to be harmless, as for the variables Squid lists itself.
    private void HideDoubtfulVariables()
    {
        var at = 0;

        foreach (var line in Each(VariableLine))
        {
            if (line.Index < at) continue;

            HideUnknownLines(at, line.Index);

            var value = line.Groups["value"];
            var lineEnd = value.Index + value.Length;
            var textEnd = value.Length > 0 && IsQuote(value.Value[0]) ? EndOfText(value.Index) : lineEnd;

            at = textEnd > lineEnd ? EndOfLine(textEnd) : lineEnd;

            if (textEnd > lineEnd || IsDoubtful(line.Groups["name"].Value, value.Value)) Hide(value.Index, at);
        }

        HideUnknownLines(at, _text.Length);
    }

    private static bool IsDoubtful(string name, string value)
    {
        var parsed = EnvExampleParser.Parse($"{name.Replace('.', '_').Replace('-', '_')}={value}").FirstOrDefault();

        return parsed == null || (parsed.Value == null && value.Length > 0) || VariableClassifier.Classify(parsed, string.Empty) is { Secret: true };
    }

    // Neither a comment nor a variable: most likely the rest of a value.
    private void HideUnknownLines(int start, int end)
    {
        while (start < end)
        {
            Check();

            var lineEnd = Math.Min(EndOfLine(start), end);

            if (!_text[start..lineEnd].TrimStart().StartsWith('#')) Hide(start, lineEnd);

            start = lineEnd + 1;
        }
    }

    private int SkipBlanks(int at)
    {
        while (at < _text.Length && _text[at] is ' ' or '\t') at++;

        return at;
    }

    private int SkipDashes(int at)
    {
        while (at < _text.Length && _text[at] is ' ' or '\t' or '-') at++;

        return at;
    }

    private bool IsLineEnd(int at) => at >= _text.Length || _text[at] is '\r' or '\n';

    // Looked up, not searched for: a file may be one long line.
    private int StartOfLine(int at)
    {
        _lineStarts ??= LineStarts();

        var found = _lineStarts.BinarySearch(at);

        return _lineStarts[found >= 0 ? found : ~found - 1];
    }

    private List<int> LineStarts()
    {
        var starts = new List<int> { 0 };

        for (var end = _text.IndexOf('\n'); end >= 0; end = _text.IndexOf('\n', end + 1)) starts.Add(end + 1);

        return starts;
    }

    private int EndOfLine(int at)
    {
        if (at >= _text.Length) return _text.Length;

        var end = _text.IndexOf('\n', at);

        return end < 0 ? _text.Length : end;
    }

    // Behind the closing quote. Behind an escaped quote the text is inside another one, whose line ends it.
    private int EndOfText(int quote)
    {
        if (quote > 0 && _text[quote - 1] == '\\') return EndOfLine(quote);

        var mark = _text[quote];

        if (string.CompareOrdinal(_text, quote, new string(mark, 3), 0, 3) == 0)
            return _text.IndexOf(new string(mark, 3), quote + 3, StringComparison.Ordinal) is var close and >= 0 ? close + 3 : _text.Length;

        for (var i = quote + 1; i < _text.Length; i++)
        {
            if (_text[i] == '\\') i++;
            else if (_text[i] == mark) return i + 1;
        }

        return _text.Length;
    }

    private int EndOfBracket(int open)
    {
        var depth = 0;

        for (var i = open; i < _text.Length; i++)
        {
            var c = _text[i];

            if (IsQuote(c)) i = EndOfText(i) - 1;
            else if (c is '{' or '[' or '(') depth++;
            else if (c is '}' or ']' or ')' && --depth == 0) return i + 1;
        }

        return _text.Length;
    }

    // Where the lines end that follow this line's end and are indented further than its first word. Empty lines in between belong to them, and so does a list that begins right under the name.
    private int EndOfIndented(int lineEnd)
    {
        var lineStart = StartOfLine(lineEnd);
        var indent = SkipDashes(lineStart) - lineStart;
        var end = Math.Min(lineEnd, _text.Length);

        for (var next = EndOfLine(lineEnd) + 1; next < _text.Length; next = EndOfLine(next) + 1)
        {
            Check();

            var first = SkipBlanks(next);

            if (IsLineEnd(first)) continue;
            if (first - next < indent || (first - next == indent && _text[first] != '-')) break;

            end = EndOfLine(next);
        }

        return end;
    }
}
