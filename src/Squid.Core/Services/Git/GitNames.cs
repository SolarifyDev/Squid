namespace Squid.Core.Services.Git;

/// <summary>Which addresses and names are handed to Git.</summary>
public static class GitNames
{
    internal const int MaxUrlLength = 2048;
    private const int MaxReferenceLength = 255;

    public static bool TryParseUrl(string text, out Uri url)
    {
        url = null;

        var candidate = text?.Trim().TrimEnd('/');

        if (string.IsNullOrEmpty(candidate) || candidate.Length > MaxUrlLength) return false;
        if (candidate.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || candidate.IndexOfAny(['\\', '@', '?', '#']) >= 0) return false;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps || parsed.Host.Length == 0) return false;

        return TryUseAsciiHost(parsed, out url);
    }

    // The address check, the pinned connection and Git must all mean the same host, so an international name is written in its ASCII form, and a closing dot dropped, once, here.
    private static bool TryUseAsciiHost(Uri parsed, out Uri url)
    {
        url = null;

        try
        {
            url = new UriBuilder(parsed) { Host = AsciiHost(parsed) }.Uri;

            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    internal static string AsciiHost(Uri url) => url.IdnHost.TrimEnd('.');

    /// <summary>A short branch or tag name, by the rules of git-check-ref-format.</summary>
    public static bool IsShortReference(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxReferenceLength || name == "@") return false;
        if (name.StartsWith('-') || name.StartsWith("refs/", StringComparison.Ordinal) || name.EndsWith('.')) return false;
        if (name.Contains("..", StringComparison.Ordinal) || name.Contains("@{", StringComparison.Ordinal)) return false;
        if (name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "~^:?*[\\".Contains(c))) return false;

        return name.Split('/').All(part => part.Length > 0 && !part.StartsWith('.') && !part.EndsWith(".lock", StringComparison.Ordinal));
    }

    /// <summary>A folder below the root of a repository, with slashes between its parts.</summary>
    public static bool IsFolder(string path)
        => path is { Length: > 0 and <= MaxUrlLength } && !path.Any(char.IsControl) && path.Split('/').All(part => part.Length > 0 && part is not ("." or ".."));

    public static bool IsCommit(string value) => value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit);
}
