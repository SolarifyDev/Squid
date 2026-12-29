namespace Squid.Core.Services.Git;

/// <summary>
/// The address of a repository, or of one of its pages, as people copy it from a browser. <paramref name="Path"/> is what a page address says after
/// <c>/tree/</c>: a branch, tag or commit and perhaps a folder. Which part is which only the repository can tell, since a branch name may hold a slash.
/// </summary>
public sealed record GitAddress(string Url, string Path)
{
    private const string FolderPage = "tree";

    // On these hosts a repository is always owner/name, and a page of it follows. GitLab, on any host, puts "/-/" in between.
    private static readonly Dictionary<string, string> PagesByHost = new(StringComparer.OrdinalIgnoreCase)
    {
        ["github.com"] = FolderPage,
        ["gitee.com"] = FolderPage,
        ["bitbucket.org"] = "src"
    };

    /// <summary>Reads an https address. A user name and password in it are dropped, and so are the query and fragment. False for anything that names no repository, such as the page of one file or of an issue.</summary>
    public static bool TryRead(string text, out GitAddress address)
    {
        address = null;

        if (!TryParse(text, out var url)) return false;

        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (!TrySplit(GitNames.AsciiHost(url), segments, out var repository, out var page) || repository.Any(HasHiddenSeparator)) return false;
        if (!GitNames.TryParseUrl(url.GetLeftPart(UriPartial.Authority) + "/" + string.Join('/', repository), out var clone)) return false;

        address = new GitAddress(clone.AbsoluteUri, page.Length == 0 ? null : string.Join('/', page.Select(Uri.UnescapeDataString)));

        return address.Path == null || GitNames.IsFolder(address.Path);
    }

    /// <summary>The address as it was given, without what <see cref="TryRead"/> drops; null when that refuses it.</summary>
    public static string Clean(string text) => TryRead(text, out _) && TryParse(text, out var url) ? url.AbsoluteUri : null;

    private static bool TryParse(string text, out Uri url)
    {
        url = null;

        var candidate = text?.Trim();

        if (string.IsNullOrEmpty(candidate) || candidate.Length > GitNames.MaxUrlLength || candidate.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')) return false;
        if (HasDots(candidate)) return false;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps || parsed.Host.Length == 0) return false;

        url = new UriBuilder(parsed) { UserName = string.Empty, Password = string.Empty, Query = string.Empty, Fragment = string.Empty }.Uri;

        return true;
    }

    // Reading the address would quietly leave them out, and it would mean another repository than it seems to.
    private static bool HasDots(string candidate) => candidate.Split('?', '#')[0].Split('/').Any(part => Uri.UnescapeDataString(part) is "." or "..");

    // One host reads it as a separator and another as part of a name.
    private static bool HasHiddenSeparator(string segment) => Uri.UnescapeDataString(segment).AsSpan().ContainsAny('/', '\\');

    private static bool TrySplit(string host, string[] segments, out string[] repository, out string[] page)
    {
        var separator = Array.IndexOf(segments, "-");

        if (separator > 0) return TryTakePage(segments, separator, separator + 1, FolderPage, out repository, out page);
        if (PagesByHost.TryGetValue(host, out var name)) return TryTakePage(segments, 2, 2, name, out repository, out page);

        (repository, page) = (segments, []);

        return segments.Length > 0;
    }

    private static bool TryTakePage(string[] segments, int repositoryLength, int pageIndex, string pageName, out string[] repository, out string[] page)
    {
        (repository, page) = (segments.Take(repositoryLength).ToArray(), segments.Skip(pageIndex + 1).ToArray());

        if (segments.Length < repositoryLength) return false;
        if (segments.Length == repositoryLength) return true;

        return page.Length > 0 && segments[pageIndex] == pageName;
    }
}
