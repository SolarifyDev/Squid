using System.Text;

namespace Squid.Core.Services.Security.Redaction;

/// <summary>A text with its secrets hidden, and how many places were.</summary>
public sealed record RedactedText(string Text, int Hidden);

/// <summary>
/// Hides the secrets of a file before anybody, or a model, is shown it. It does not parse a format, so a damaged file or one of an unknown kind is treated like any other: the value of a name that says it is a secret
/// goes, however name and value are written, and so does whatever looks like a credential or like something random. Names stay, and every line stays where it was, so a line number still fits the file. In doubt it hides:
/// a value too many costs somebody a question, while one shown cannot be taken back. A short secret of plain letters under a name that says nothing (<c>greeting: hunter</c>) cannot be told from any other word.
/// </summary>
public sealed partial class SecretRedactor
{
    public const string Marker = "[hidden]";

    private readonly string _text;
    private readonly List<(int Start, int End)> _spans = new();

    private SecretRedactor(string text)
    {
        _text = text;
    }

    /// <summary>Throws <see cref="System.Text.RegularExpressions.RegexMatchTimeoutException"/> for a text that would take too long: it must then not be shown at all.</summary>
    public static RedactedText Redact(string path, string text)
    {
        var redactor = new SecretRedactor(text);

        redactor.HideShapes();
        redactor.HideNamedValues();
        redactor.HidePairs();

        if (IsVariablesFile(path)) redactor.HideDoubtfulVariables();

        return redactor.Build();
    }

    /// <summary>A path without what looks like a credential in it.</summary>
    public static string RedactPath(string path)
    {
        var redactor = new SecretRedactor(path);

        redactor.HideShapes();

        return redactor.Build().Text;
    }

    private static bool IsVariablesFile(string path) => path[(path.LastIndexOf('/') + 1)..].StartsWith(".env", StringComparison.OrdinalIgnoreCase);

    private void Hide(int start, int end)
    {
        while (start < end && char.IsWhiteSpace(_text[start])) start++;
        while (end > start && char.IsWhiteSpace(_text[end - 1])) end--;

        if (start < end) _spans.Add((start, end));
    }

    private RedactedText Build()
    {
        if (_spans.Count == 0) return new RedactedText(_text, 0);

        var merged = Merge();
        var result = new StringBuilder(_text.Length);
        var at = 0;

        foreach (var (start, end) in merged)
        {
            result.Append(_text, at, start - at).Append(Marker);

            // A key of thirty lines is still thirty lines, so what follows it keeps its line number.
            foreach (var c in _text.AsSpan(start, end - start))
                if (c is '\r' or '\n') result.Append(c);

            at = end;
        }

        return new RedactedText(result.Append(_text, at, _text.Length - at).ToString(), merged.Count);
    }

    private List<(int Start, int End)> Merge()
    {
        var merged = new List<(int Start, int End)>();

        foreach (var span in _spans.OrderBy(s => s.Start))
        {
            if (merged.Count > 0 && span.Start <= merged[^1].End) merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, span.End));
            else merged.Add(span);
        }

        return merged;
    }
}
