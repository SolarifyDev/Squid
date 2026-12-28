using System.IO.Compression;

namespace Squid.Core.Services.Git;

/// <summary>Symbolic links in the zip of a repository. Whoever unpacks it, on whichever system, must not be led out of the folder it is unpacked into.</summary>
public static class GitLinks
{
    private const int TypeBits = 0xF000;
    private const int LinkType = 0xA000;

    // No system takes a longer path.
    private const int MaxTargetBytes = 4096;

    /// <summary>
    /// The links that lead out of the zip, and the ones that something else in it would be unpacked through: a link there is not where its path says, so nothing could be known of where it leads. A tree made by hand can
    /// hold a link and a folder of one name; on a system that takes two names for one when only the case differs, any tree can.
    /// </summary>
    public static IReadOnlyList<ZipArchiveEntry> LeadingOut(ZipArchive zip)
    {
        var links = zip.Entries.Where(IsLink).ToList();

        if (links.Count == 0) return links;

        var folders = zip.Entries.SelectMany(e => FoldersAbove(e.FullName)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return links.Where(l => folders.Contains(l.FullName) || !StaysInside(l.FullName, ReadTarget(l))).ToList();
    }

    private static IEnumerable<string> FoldersAbove(string path)
    {
        for (var end = path.IndexOf('/'); end > 0; end = path.IndexOf('/', end + 1)) yield return path[..end];
    }

    /// <summary>
    /// Whether a link at <paramref name="path"/> can only lead to something in the same folder tree. Going up is allowed at the start of the target alone: there it leaves folders that are known to be real ones,
    /// while after a name it could leave a folder that is a link itself, to somewhere else than its path says. So links that each stay inside stay inside together.
    /// </summary>
    public static bool StaysInside(string path, string target)
    {
        if (string.IsNullOrEmpty(target) || target.StartsWith('/')) return false;

        var steps = target.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(step => step != ".").ToList();
        var up = steps.TakeWhile(step => step == "..").Count();

        return up <= path.Count(c => c == '/') && !steps.Skip(up).Contains("..");
    }

    private static bool IsLink(ZipArchiveEntry entry) => ((entry.ExternalAttributes >> 16) & TypeBits) == LinkType;

    private static string ReadTarget(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxTargetBytes) return null;

        using var reader = new StreamReader(entry.Open());

        return reader.ReadToEnd();
    }
}
