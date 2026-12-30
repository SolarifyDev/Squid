using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;

namespace Squid.Core.Services.ProjectTriggers.GitRepositories;

public record GitRepositoryReadRequest(string Url, string Branch, int? AccountId, int SpaceId)
{
    public Func<string, bool> MatchPath { get; init; }
}

public record GitRepositorySnapshot(string Commit, bool HasMatchingChanges, bool BaselineReset = false);

public interface IGitRepositoryClient : IScopedDependency
{
    Task ValidateAsync(GitRepositoryReadRequest request, CancellationToken ct);
    Task<GitRepositorySnapshot> ReadAsync(GitRepositoryReadRequest request, string previousCommit, CancellationToken ct);
}

public sealed class GitRepositoryClient(IGitRemoteReader reader, IGitCredentialResolver credentials, GitSourceSetting setting) : IGitRepositoryClient
{
    private const int HistoryDepth = 128;
    private readonly SemaphoreSlim _credentialGate = new(1);

    public async Task ValidateAsync(GitRepositoryReadRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateRequest(request);
        await ResolveCredentialsAsync(request, ct).ConfigureAwait(false);
    }

    public async Task<GitRepositorySnapshot> ReadAsync(GitRepositoryReadRequest request, string previousCommit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateRequest(request);
        if (!string.IsNullOrEmpty(previousCommit) && !GitNames.IsCommit(previousCommit))
            throw new GitSourceException(GitSourceErrorKind.InvalidReference);

        var credential = await ResolveCredentialsAsync(request, ct).ConfigureAwait(false);
        var source = new GitSource(GitRepositoryTriggerConfiguration.NormalizeUrl(request.Url), request.Branch, credential)
            { RequireBranch = true, PublicOnly = true, OmitBlobs = true };
        var revision = await reader.ResolveAsync(source, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(previousCommit) || string.Equals(revision.Commit, previousCommit, StringComparison.OrdinalIgnoreCase))
            return new GitRepositorySnapshot(revision.Commit, false);

        using var repository = await reader.FetchAsync(source, HistoryDepth, ct).ConfigureAwait(false);
        var head = repository.Revision.Commit;
        if (!GitNames.IsCommit(head)) throw new GitSourceException(GitSourceErrorKind.Failed);

        var exists = await repository.TryRunAsync(["cat-file", "-e", previousCommit + "^{commit}"], 1024, ct).ConfigureAwait(false);
        if (exists.ExitCode != 0)
            return new GitRepositorySnapshot(head, false, BaselineReset: true);

        if (request.MatchPath != null)
            return new GitRepositorySnapshot(head,
                await repository.HasMatchingPathAsync(previousCommit, head, request.MatchPath, ct).ConfigureAwait(false));

        // A tree comparison skips empty commits without enumerating any filenames.
        var trees = await repository.RunAsync(["rev-parse", previousCommit + "^{tree}", head + "^{tree}"], 1024, ct)
            .ConfigureAwait(false);
        var ids = trees.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (ids.Length != 2) throw new GitSourceException(GitSourceErrorKind.Failed);
        return new GitRepositorySnapshot(head, ids[0] != ids[1]);
    }

    private void ValidateRequest(GitRepositoryReadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SpaceId <= 0 || request.AccountId is <= 0)
            throw new ArgumentException("A valid space and, if supplied, a valid Git account are required.", nameof(request));
        if (!GitNames.TryParseUrl(request.Url, out var url))
            throw new GitSourceException(GitSourceErrorKind.InvalidUrl);
        if (!GitNames.IsShortReference(request.Branch))
            throw new GitSourceException(GitSourceErrorKind.InvalidReference);
        if (request.AccountId is int accountId && !setting.AllowsCredentials(accountId, url))
            throw new GitSourceException(GitSourceErrorKind.CredentialOriginDenied);
    }

    private async Task<GitCredential> ResolveCredentialsAsync(GitRepositoryReadRequest request, CancellationToken ct)
    {
        if (request.AccountId is not { } accountId) return null;

        // Account providers in this scope share a DbContext. Only the remote Git operations run concurrently.
        await _credentialGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await credentials.ResolveAsync(accountId, request.SpaceId, ct).ConfigureAwait(false); }
        finally { _credentialGate.Release(); }
    }
}
