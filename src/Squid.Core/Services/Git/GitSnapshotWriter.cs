using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;
using Squid.Message.Models.Git;

namespace Squid.Core.Services.Git;

public interface IGitSnapshotWriter : IScopedDependency
{
    /// <summary>Writes the source's files to <paramref name="zipPath"/>, exactly as committed. Size and file count are checked before the zip is written.</summary>
    Task<GitSnapshot> WriteAsync(GitSource source, string zipPath, CancellationToken ct);
}

public sealed class GitSnapshotWriter(IGitRemoteReader reader, GitSourceSetting setting) : IGitSnapshotWriter
{
    private const long MaxListingBytes = 64 * 1024 * 1024;
    private const string SubmoduleMode = "160000";
    private const string LfsPointer = "^version https://git-lfs.github.com/spec/v1$";

    private sealed record Listing(int FileCount, long ContentBytes, bool HasSubmodules);

    public async Task<GitSnapshot> WriteAsync(GitSource source, string zipPath, CancellationToken ct)
    {
        using var repository = await reader.FetchAsync(source, depth: 1, ct).ConfigureAwait(false);

        var listing = await ListAsync(repository, ct).ConfigureAwait(false);

        EnsureWithinLimits(listing);

        var usesLfs = await UsesLfsAsync(repository, ct).ConfigureAwait(false);

        await ArchiveAsync(repository, Path.GetFullPath(zipPath), ct).ConfigureAwait(false);

        return new GitSnapshot(repository.Revision, listing.FileCount, listing.ContentBytes, listing.HasSubmodules, usesLfs);
    }

    // A few kilobytes of nested folders can unpack to millions of files, so the listing itself is capped as well.
    private static async Task<Listing> ListAsync(GitFetchedRepository repository, CancellationToken ct)
    {
        var output = await repository.RunAsync(["ls-tree", "-r", "-l", "-z", repository.Revision.Commit], MaxListingBytes, ct).ConfigureAwait(false);
        var entries = output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(e => e.Split('\t', 2)[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        var files = entries.Where(e => e[0] != SubmoduleMode).ToList();

        return new Listing(files.Count, files.Sum(f => long.Parse(f[3])), files.Count < entries.Count);
    }

    private void EnsureWithinLimits(Listing listing)
    {
        if (listing.FileCount > setting.MaxFiles || listing.ContentBytes > setting.MaxSizeBytes)
            throw new GitSourceException(GitSourceErrorKind.TooLarge);
    }

    private static async Task<bool> UsesLfsAsync(GitFetchedRepository repository, CancellationToken ct)
    {
        var search = await repository.TryRunAsync(["grep", "--quiet", "-I", "-e", LfsPointer, repository.Revision.Commit], 1024, ct).ConfigureAwait(false);

        return search.ExitCode == 0;
    }

    // A repository's own .gitattributes can leave files out of an archive, or rewrite them (past the size limit too); info/attributes outranks it.
    private static async Task ArchiveAsync(GitFetchedRepository repository, string zipPath, CancellationToken ct)
    {
        var info = Directory.CreateDirectory(Path.Combine(repository.Directory, "info"));

        await File.WriteAllTextAsync(Path.Combine(info.FullName, "attributes"), "* -export-ignore -export-subst -text -ident -working-tree-encoding\n", ct).ConfigureAwait(false);

        try
        {
            await repository.RunAsync(["archive", "--format=zip", $"--output={zipPath}", repository.Revision.Commit], 1024, ct).ConfigureAwait(false);
        }
        catch
        {
            // Git creates the file before it can fail, and half a zip must not pass for a snapshot.
            File.Delete(zipPath);
            throw;
        }
    }
}
