using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Squid.Core.Services.Security.Redaction.Exceptions;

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
    private readonly bool _listsPackages;
    private readonly TimeSpan _limit;
    private readonly CancellationToken _ct;
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly List<(int Start, int End)> _spans = new();

    private SecretRedactor(string path, string text, TimeSpan limit, CancellationToken ct)
    {
        _text = text;
        _listsPackages = path[(path.LastIndexOf('/') + 1)..] is "package.json" or "composer.json";
        _limit = limit;
        _ct = ct;
    }

    /// <summary>Throws <see cref="RedactionTimedOutException"/> for a text that takes longer than <paramref name="limit"/>: it must then not be shown at all.</summary>
    public static RedactedText Redact(string path, string text, TimeSpan limit, CancellationToken ct) => new SecretRedactor(path, text, limit, ct).Run(r =>
    {
        r.HideShapes();
        r.HideNamedValues();
        r.HidePairs();
        r.HideCommands();

        if (IsVariablesFile(path)) r.HideDoubtfulVariables();
    });

    /// <summary>A path without what looks like a credential in it.</summary>
    public static string RedactPath(string path, TimeSpan limit, CancellationToken ct) => new SecretRedactor(path, path, limit, ct).Run(r => r.HideShapes()).Text;

    private RedactedText Run(Action<SecretRedactor> hide)
    {
        try
        {
            Check();
            hide(this);

            return Build();
        }
        catch (RegexMatchTimeoutException ex)
        {
            throw new RedactionTimedOutException(_limit, ex);
        }
    }

    // In every loop: the text comes from a stranger, who may have written it to keep this server busy.
    private void Check()
    {
        _ct.ThrowIfCancellationRequested();

        if (Stopwatch.GetElapsedTime(_startedAt) > _limit) throw new RedactionTimedOutException(_limit);
    }

    private IEnumerable<Match> Each(Regex pattern) => Each(pattern, _text);

    private IEnumerable<Match> Each(Regex pattern, string text)
    {
        for (var match = pattern.Match(text); match.Success; match = match.NextMatch())
        {
            Check();

            yield return match;
        }

        Check();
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
            Check();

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
