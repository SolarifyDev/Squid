using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;
using Squid.Message.Models.Git;

namespace Squid.Core.Services.Git;

/// <summary>Reads repositories over HTTPS from any host (GitHub, GitLab, Gitee, self-hosted). Every failure is a <see cref="GitSourceException"/> that says why.</summary>
public interface IGitRemoteReader : IScopedDependency
{
    /// <summary>Finds the commit a source names now, without downloading anything. A full commit is taken as given; only fetching it proves it exists.</summary>
    Task<GitRevision> ResolveAsync(GitSource source, CancellationToken ct);

    /// <summary>Downloads the source's commit and <paramref name="depth"/> - 1 commits before it. The caller disposes the result.</summary>
    Task<GitFetchedRepository> FetchAsync(GitSource source, int depth, CancellationToken ct);
}

public sealed class GitRemoteReader(GitSourceSetting setting) : IGitRemoteReader
{
    private const string BranchRefPrefix = "refs/heads/";
    private const string PinnedConnectionKey = "http.curloptResolve";
    private static volatile bool _canPinVerified;

    private sealed record Remote(string Url, GitProcessOptions Options, string Directory);

    // What a reference turned out to be: Name is what a fetch asks the remote for.
    private sealed record Found(string Url, string Name, string Reference, string Commit);

    public async Task<GitRevision> ResolveAsync(GitSource source, CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("squid-git-").FullName;

        try
        {
            var remote = await ConnectAsync(source, directory, ct).ConfigureAwait(false);
            var found = await FindAsync(remote, source, ct).ConfigureAwait(false);

            return new GitRevision(found.Url, found.Reference, found.Commit);
        }
        finally
        {
            GitFetchedRepository.Delete(directory);
        }
    }

    public async Task<GitFetchedRepository> FetchAsync(GitSource source, int depth, CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("squid-git-").FullName;

        try
        {
            var remote = await ConnectAsync(source, directory, ct).ConfigureAwait(false);
            var found = await FindAsync(remote, source, ct).ConfigureAwait(false);
            var commit = await DownloadAsync(remote with { Url = found.Url }, found, depth, source.OmitBlobs, ct).ConfigureAwait(false);

            return new GitFetchedRepository(directory, new GitRevision(found.Url, found.Reference, commit), setting.CommandTimeout);
        }
        catch
        {
            GitFetchedRepository.Delete(directory);
            throw;
        }
    }

    private async Task<Remote> ConnectAsync(GitSource source, string directory, CancellationToken ct)
    {
        if (!GitNames.TryParseUrl(source.Url, out var url))
            throw new GitSourceException(GitSourceErrorKind.InvalidUrl);

        var reference = source.Reference;
        var validReference = source.RequireBranch
            ? GitNames.IsShortReference(reference)
            : string.IsNullOrEmpty(reference) || GitNames.IsCommit(reference) || GitNames.IsShortReference(reference);

        if (!validReference)
            throw new GitSourceException(GitSourceErrorKind.InvalidReference);

        var options = await GitConnectionPolicy.PrepareAsync(url, source.PublicOnly, setting, ct).ConfigureAwait(false);

        if (options.Resolve != null) await EnsureCanPinAsync(directory, ct).ConfigureAwait(false);

        return new Remote(url.AbsoluteUri.TrimEnd('/'), options with { AuthorizationHeader = source.Credential?.AuthorizationHeader }, directory);
    }

    // An older Git ignores the key without a word and would connect to whatever the name resolves to by then.
    private async Task EnsureCanPinAsync(string directory, CancellationToken ct)
    {
        if (_canPinVerified) return;

        var known = await GitProcess.RunAsync(directory, ["help", "--config"], new GitProcessOptions(setting.CommandTimeout), ct).ConfigureAwait(false);

        if (!known.Output.Split('\n').Any(line => line.Trim().Equals(PinnedConnectionKey, StringComparison.OrdinalIgnoreCase)))
            throw new GitSourceException(GitSourceErrorKind.GitUnavailable);

        _canPinVerified = true;
    }

    private static async Task<Found> FindAsync(Remote remote, GitSource source, CancellationToken ct)
    {
        if (source.RequireBranch)
        {
            var branchRef = BranchRefPrefix + source.Reference;
            var (branchUrl, branchOutput) = await ListAsync(remote, [branchRef], ct).ConfigureAwait(false);

            if (ReadLines(branchOutput).TryGetValue(branchRef, out var commit))
                return new Found(branchUrl, branchRef, source.Reference, commit);

            throw new GitSourceException(GitSourceErrorKind.ReferenceNotFound);
        }

        var isNamed = !string.IsNullOrEmpty(source.Reference) && !GitNames.IsCommit(source.Reference);
        string[] patterns = isNamed ? [$"refs/heads/{source.Reference}", $"refs/tags/{source.Reference}", $"refs/tags/{source.Reference}^{{}}"] : ["HEAD"];

        var (url, output) = await ListAsync(remote, patterns, ct).ConfigureAwait(false);

        if (isNamed) return FindNamed(url, source.Reference, output);
        if (!string.IsNullOrEmpty(source.Reference)) return new Found(url, source.Reference, source.Reference, source.Reference.ToLowerInvariant());

        return FindDefaultBranch(url, output);
    }

    // GitLab answers a page address (no .git) with a redirect to the clone address. Asking there directly keeps redirects off, and the credential on this host.
    private static async Task<(string Url, string Output)> ListAsync(Remote remote, string[] patterns, CancellationToken ct)
    {
        try
        {
            return (remote.Url, await ListOnceAsync(remote, patterns, ct).ConfigureAwait(false));
        }
        catch (GitSourceException ex) when (ex.Kind == GitSourceErrorKind.Redirected && !remote.Url.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            var cloneUrl = remote.Url + ".git";

            return (cloneUrl, await ListOnceAsync(remote with { Url = cloneUrl }, patterns, ct).ConfigureAwait(false));
        }
    }

    private static Task<string> ListOnceAsync(Remote remote, string[] patterns, CancellationToken ct) => RunRemoteAsync(remote, ["ls-remote", "--symref", "--", remote.Url, .. patterns], ct);

    // A branch wins over a tag of the same name. An annotated tag is an object of its own; its "^{}" line is the commit it points to.
    private static Found FindNamed(string url, string reference, string output)
    {
        var lines = ReadLines(output);

        if (lines.TryGetValue($"refs/heads/{reference}", out var branch)) return new Found(url, $"refs/heads/{reference}", reference, branch);

        var tag = $"refs/tags/{reference}";

        if (lines.TryGetValue(tag + "^{}", out var commit) || lines.TryGetValue(tag, out commit)) return new Found(url, tag, reference, commit);

        throw new GitSourceException(GitSourceErrorKind.ReferenceNotFound);
    }

    private static Found FindDefaultBranch(string url, string output)
    {
        if (!ReadLines(output).TryGetValue("HEAD", out var commit))
            throw new GitSourceException(GitSourceErrorKind.ReferenceNotFound);

        const string prefix = "ref: refs/heads/";
        var symbolic = output.Split('\n').FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..].Split('\t')[0];

        return new Found(url, "HEAD", symbolic ?? commit, commit);
    }

    private static Dictionary<string, string> ReadLines(string output)
    {
        var commits = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var parts in output.Split('\n').Select(line => line.TrimEnd('\r').Split('\t')))
        {
            if (parts.Length == 2 && GitNames.IsCommit(parts[0])) commits[parts[1]] = parts[0];
        }

        return commits;
    }

    // The commit comes from what arrived, not from the listing: the branch may have moved in between.
    private static async Task<string> DownloadAsync(Remote remote, Found found, int depth, bool omitBlobs, CancellationToken ct)
    {
        await RunRemoteAsync(remote, ["init", "--quiet", "--bare", "--template="], ct).ConfigureAwait(false);

        if (omitBlobs)
        {
            var filtered = await GitProcess.RunAsync(
                remote.Directory,
                ["fetch", "--quiet", $"--depth={depth}", "--no-tags", "--filter=blob:none", "--", remote.Url, found.Name],
                remote.Options, ct).ConfigureAwait(false);

            if (filtered.ExitCode != 0)
            {
                var filterUnsupported = filtered.Error.Contains("filter", StringComparison.OrdinalIgnoreCase);

                if (!filterUnsupported)
                {
                    var kind = GitFailure.KindOf(filtered.Error, remote.Options.AuthorizationHeader != null);
                    Log.Warning("Git fetch failed for {Host} with exit code {ExitCode}: {Kind}", new Uri(remote.Url).IdnHost, filtered.ExitCode, kind);
                    throw new GitSourceException(kind);
                }

                await RunRemoteAsync(remote, ["fetch", "--quiet", $"--depth={depth}", "--no-tags", "--", remote.Url, found.Name], ct).ConfigureAwait(false);
            }
            else
            {
                await StripPromisorConfigurationAsync(remote, ct).ConfigureAwait(false);
            }
        }
        else
        {
            await RunRemoteAsync(remote, ["fetch", "--quiet", $"--depth={depth}", "--no-tags", "--", remote.Url, found.Name], ct).ConfigureAwait(false);
        }

        return (await RunRemoteAsync(remote, ["rev-parse", "--verify", "FETCH_HEAD^{commit}"], ct).ConfigureAwait(false)).Trim();
    }

    // A partial fetch writes remote.<url>.promisor = true into the bare repo's config, which would let later local commands
    // (such as git cat-file -e on a missing commit) silently contact the remote without our pinned address. Remove it immediately.
    private static async Task StripPromisorConfigurationAsync(Remote remote, CancellationToken ct)
    {
        var localOptions = new GitProcessOptions(remote.Options.Timeout) { AllowNetwork = false };

        await GitProcess.RunAsync(remote.Directory, ["config", "--remove-section", $"remote.{remote.Url}"], localOptions, ct).ConfigureAwait(false);
        await GitProcess.RunAsync(remote.Directory, ["config", "--unset-all", "extensions.partialclone"], localOptions, ct).ConfigureAwait(false);
    }

    private static async Task<string> RunRemoteAsync(Remote remote, string[] arguments, CancellationToken ct)
    {
        var result = await GitProcess.RunAsync(remote.Directory, arguments, remote.Options, ct).ConfigureAwait(false);

        if (result.ExitCode == 0) return result.Output;

        var kind = GitFailure.KindOf(result.Error, remote.Options.AuthorizationHeader != null);

        Log.Warning("Git {Command} failed for {Host} with exit code {ExitCode}: {Kind}", arguments[0], new Uri(remote.Url).IdnHost, result.ExitCode, kind);

        throw new GitSourceException(kind);
    }
}
