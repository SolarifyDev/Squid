using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;
using Squid.Message.Models.Git;

namespace Squid.Core.Services.Git;

public interface IGitSnapshotWriter : IScopedDependency
{
    /// <summary>Writes the files of a location to <paramref name="zipPath"/>, exactly as committed, without those that look like secrets. Size and file count are checked before the zip is written.</summary>
    Task<GitSnapshot> WriteAsync(GitLocation location, string zipPath, CancellationToken ct);
}

public sealed class GitSnapshotWriter(IGitRemoteReader reader, GitSourceSetting setting) : IGitSnapshotWriter
{
    private const long MaxListingBytes = 64 * 1024 * 1024;
    private const string SubmoduleMode = "160000";
    private const string LfsPointer = "^version https://git-lfs.github.com/spec/v1$";

    private sealed record Listing(int FileCount, long ContentBytes, bool HasSubmodules, IReadOnlyList<string> Secrets);

    private sealed record Entry(string Mode, string Size, string Path);

    public async Task<GitSnapshot> WriteAsync(GitLocation location, string zipPath, CancellationToken ct)
    {
        using var repository = await reader.FetchAsync(location.Source, depth: 1, ct).ConfigureAwait(false);

        var tree = await FindTreeAsync(repository, location.Folder, ct).ConfigureAwait(false);
        var listing = await ListAsync(repository, tree, location.Folder, ct).ConfigureAwait(false);

        EnsureWithinLimits(listing);

        var kept = await WithoutAsync(repository, tree, listing.Secrets, ct).ConfigureAwait(false);
        var usesLfs = await UsesLfsAsync(repository, kept, ct).ConfigureAwait(false);

        var dated = await WithDateAsync(repository, kept, ct).ConfigureAwait(false);

        await ArchiveAsync(repository, dated, Path.GetFullPath(zipPath), ct).ConfigureAwait(false);

        return new GitSnapshot(repository.Revision, listing.FileCount, listing.ContentBytes, listing.HasSubmodules, usesLfs, listing.Secrets);
    }

    private static async Task<string> FindTreeAsync(GitFetchedRepository repository, string folder, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(folder)) return repository.Revision.Commit;

        if (!GitNames.IsFolder(folder))
            throw new GitSourceException(GitSourceErrorKind.FolderNotFound);

        var found = await FindObjectAsync(repository, $"{repository.Revision.Commit}:{folder}", ct).ConfigureAwait(false);

        return await FindObjectAsync(repository, $"{found}^{{tree}}", ct).ConfigureAwait(false);
    }

    // Asked twice, because after the colon everything is the path: "^{tree}" would be part of the folder's name there.
    private static async Task<string> FindObjectAsync(GitFetchedRepository repository, string name, CancellationToken ct)
    {
        var found = await repository.TryRunAsync(["rev-parse", "--verify", "--quiet", name], 1024, ct).ConfigureAwait(false);

        return found.ExitCode == 0 ? found.Output.Trim() : throw new GitSourceException(GitSourceErrorKind.FolderNotFound);
    }

    // A few kilobytes of nested folders can unpack to millions of files, so the listing itself is capped as well.
    private static async Task<Listing> ListAsync(GitFetchedRepository repository, string tree, string folder, CancellationToken ct)
    {
        var output = await repository.RunAsync(["ls-tree", "-r", "-l", "-z", tree], MaxListingBytes, ct).ConfigureAwait(false);
        var entries = output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(ReadEntry).ToList();
        var files = entries.Where(e => e.Mode != SubmoduleMode).ToList();
        var above = string.IsNullOrEmpty(folder) ? "" : folder + "/";
        var secrets = files.Where(f => GitSecretFiles.Matches(above + f.Path)).ToList();

        return new Listing(files.Count - secrets.Count, files.Except(secrets).Sum(f => long.Parse(f.Size)), files.Count < entries.Count, secrets.Select(f => f.Path).ToList());
    }

    // "<mode> <type> <object> <size>", a tab, then the path.
    private static Entry ReadEntry(string line)
    {
        var parts = line.Split('\t', 2);
        var facts = parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return new Entry(facts[0], facts[3], parts[1]);
    }

    private void EnsureWithinLimits(Listing listing)
    {
        if (listing.FileCount > setting.MaxFiles || listing.ContentBytes > setting.MaxSizeBytes)
            throw new GitSourceException(GitSourceErrorKind.TooLarge);
    }

    // Taken out of the tree itself, by exact path, rather than named in a pattern the archive might read differently. The empty folder stands in for a checkout, which "rm" asks for.
    private static async Task<string> WithoutAsync(GitFetchedRepository repository, string tree, IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0) return tree;

        var checkout = Directory.CreateDirectory(Path.Combine(repository.Directory, "squid-checkout")).FullName;
        var list = Path.Combine(repository.Directory, "squid-left-out");

        await File.WriteAllTextAsync(list, string.Join('\0', paths), ct).ConfigureAwait(false);
        await repository.RunAsync(["read-tree", tree], 1024, ct).ConfigureAwait(false);
        await repository.RunAsync([$"--git-dir={repository.Directory}", $"--work-tree={checkout}", "--literal-pathspecs", "rm", "--cached", "--force", "--quiet", $"--pathspec-from-file={list}", "--pathspec-file-nul"], 1024, ct).ConfigureAwait(false);

        return (await repository.RunAsync(["write-tree"], 1024, ct).ConfigureAwait(false)).Trim();
    }

    private static async Task<bool> UsesLfsAsync(GitFetchedRepository repository, string tree, CancellationToken ct)
    {
        var search = await repository.TryRunAsync(["grep", "--quiet", "-I", "-e", LfsPointer, tree], 1024, ct).ConfigureAwait(false);

        return search.ExitCode == 0;
    }

    // An archive of a bare tree carries the time of day, so one commit would give another zip every time. A commit made for the tree gives it the time of the one it came from.
    private static async Task<string> WithDateAsync(GitFetchedRepository repository, string tree, CancellationToken ct)
    {
        if (tree == repository.Revision.Commit) return tree;

        var date = (await repository.RunAsync(["show", "--no-patch", "--format=%ct", repository.Revision.Commit], 1024, ct).ConfigureAwait(false)).Trim();
        var file = Path.Combine(repository.Directory, "squid-commit");

        await File.WriteAllTextAsync(file, $"tree {tree}\nauthor Squid <squid> {date} +0000\ncommitter Squid <squid> {date} +0000\n\nsnapshot\n", ct).ConfigureAwait(false);

        return (await repository.RunAsync(["hash-object", "-t", "commit", "-w", file], 1024, ct).ConfigureAwait(false)).Trim();
    }

    // A repository's own .gitattributes can leave files out of an archive, or rewrite them (past the size limit too); info/attributes outranks it.
    private static async Task ArchiveAsync(GitFetchedRepository repository, string commit, string zipPath, CancellationToken ct)
    {
        var info = Directory.CreateDirectory(Path.Combine(repository.Directory, "info"));

        await File.WriteAllTextAsync(Path.Combine(info.FullName, "attributes"), "* -export-ignore -export-subst -text -ident -working-tree-encoding\n", ct).ConfigureAwait(false);

        try
        {
            await repository.RunAsync(["archive", "--format=zip", $"--output={zipPath}", commit], 1024, ct).ConfigureAwait(false);
        }
        catch
        {
            // Git creates the file before it can fail, and half a zip must not pass for a snapshot.
            File.Delete(zipPath);
            throw;
        }
    }
}
