using System.IO.Compression;

namespace Squid.Core.Services.Git;

/// <summary>Symbolic links in the zip of a repository. Whoever unpacks it, on whichever system, must not be led out of the folder it is unpacked into.</summary>
public static class GitLinks
{
    private const int TypeBits = 0xF000;
    private const int LinkType = 0xA000;

    // No system takes a longer path.
    private const int MaxTargetBytes = 4096;

    /// <summary>The links that lead out of the zip, by path.</summary>
    public static IReadOnlyList<ZipArchiveEntry> LeadingOut(ZipArchive zip) => zip.Entries.Where(e => IsLink(e) && !StaysInside(e.FullName, ReadTarget(e))).ToList();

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
