using System.Text.Json;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Git;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;

namespace Squid.Core.Services.ProjectTriggers.GitRepositories;

public record GitRepositoryReadRequest(string Url, string Branch, int? AccountId, int SpaceId);
public record GitRepositorySnapshot(string Commit, string[] ChangedPaths, bool BaselineReset = false);

public interface IGitRepositoryClient : IScopedDependency
{
    Task ValidateAsync(GitRepositoryReadRequest request, CancellationToken ct);
    Task<GitRepositorySnapshot> ReadAsync(GitRepositoryReadRequest request, string previousCommit, CancellationToken ct);
}

public sealed class GitRepositoryClient(
    IDeploymentAccountDataProvider accounts, IAuthorizationService authorization, ICurrentUser currentUser, IGitRemoteReader reader) : IGitRepositoryClient
{
    private const string ErrorMessage = "Git repository could not be read.";
    private const int HistoryDepth = 128;
    private const int MaxChangedPathsBytes = 1024 * 1024;
    private readonly SemaphoreSlim _credentialGate = new(1);

    public async Task ValidateAsync(GitRepositoryReadRequest request, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            ValidateRequest(request);
            await ResolveCredentialsAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (PermissionDeniedException) { throw; }
        catch
        {
            throw new ArgumentException(ErrorMessage);
        }
    }

    public async Task<GitRepositorySnapshot> ReadAsync(GitRepositoryReadRequest request, string previousCommit, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            ValidateRequest(request);
            if (!string.IsNullOrEmpty(previousCommit) && !GitNames.IsCommit(previousCommit))
                throw new InvalidOperationException(ErrorMessage);

            var credential = await ResolveCredentialsAsync(request, ct).ConfigureAwait(false);
            var source = new GitSource(GitRepositoryTriggerConfiguration.NormalizeUrl(request.Url), "refs/heads/" + request.Branch, credential);
            var remoteHead = (await reader.ResolveAsync(source, ct).ConfigureAwait(false)).Commit;

            if (string.IsNullOrEmpty(previousCommit) || string.Equals(remoteHead, previousCommit, StringComparison.OrdinalIgnoreCase))
                return new GitRepositorySnapshot(remoteHead, []);

            using var repository = await reader.FetchAsync(source, HistoryDepth, ct).ConfigureAwait(false);
            var head = repository.Revision.Commit;
            if (!GitNames.IsCommit(head)) throw new InvalidOperationException(ErrorMessage);

            var exists = await repository.TryRunAsync(["cat-file", "-e", previousCommit + "^{commit}"], MaxChangedPathsBytes, ct).ConfigureAwait(false);
            if (exists.ExitCode != 0)
                return new GitRepositorySnapshot(head, [], BaselineReset: true);

            var paths = await repository.RunAsync(["diff", "--name-only", "-z", "--no-renames", previousCommit, head, "--"], MaxChangedPathsBytes, ct).ConfigureAwait(false);
            return new GitRepositorySnapshot(head, paths.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (PermissionDeniedException) { throw; }
        catch (ArgumentException) { throw new ArgumentException(ErrorMessage); }
        catch
        {
            throw new InvalidOperationException(ErrorMessage);
        }
    }

    private static void ValidateRequest(GitRepositoryReadRequest request)
    {
        if (request == null || request.SpaceId <= 0 || request.AccountId is <= 0
            || !GitNames.TryParseUrl(request.Url, out _)
            || !GitNames.IsShortReference(request.Branch))
            throw new ArgumentException(ErrorMessage);
    }

    private async Task<GitCredential> ResolveCredentialsAsync(GitRepositoryReadRequest request, CancellationToken ct)
    {
        if (!request.AccountId.HasValue) return null;

        // Account providers in this scope share a DbContext. Only the remote Git operations run concurrently.
        await _credentialGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await ReadCredentialsAsync(request, ct).ConfigureAwait(false); }
        finally { _credentialGate.Release(); }
    }

    private async Task<GitCredential> ReadCredentialsAsync(GitRepositoryReadRequest request, CancellationToken ct)
    {
        if (!currentUser.IsInternal)
        {
            if (!currentUser.Id.HasValue) throw new PermissionDeniedException(Permission.AccountView, "User identity not resolved.");
            await authorization.EnsurePermissionAsync(new PermissionCheckRequest
            {
                UserId = currentUser.Id.Value,
                Permission = Permission.AccountView,
                SpaceId = request.SpaceId
            }, ct).ConfigureAwait(false);
        }

        var account = await accounts.GetAccountByIdAsync(request.AccountId.Value, ct).ConfigureAwait(false);
        if (account == null || account.SpaceId != request.SpaceId || account.AccountType != AccountType.UsernamePassword)
            throw new InvalidOperationException(ErrorMessage);
        if (!string.IsNullOrEmpty(account.EnvironmentIds))
        {
            var environments = JsonSerializer.Deserialize<int[]>(account.EnvironmentIds);
            if (environments == null || environments.Length != 0) throw new InvalidOperationException(ErrorMessage);
        }

        var credentials = DeploymentAccountCredentialsConverter.Deserialize(account.AccountType, account.Credentials) as UsernamePasswordCredentials;
        if (credentials == null || string.IsNullOrEmpty(credentials.Username) || credentials.Username.Contains(':')
            || credentials.Username.Any(char.IsControl) || string.IsNullOrEmpty(credentials.Password))
            throw new InvalidOperationException(ErrorMessage);
        return new GitCredential(credentials.Username, credentials.Password);
    }

}
