using System.Text;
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
    IDeploymentAccountDataProvider accounts, IAuthorizationService authorization, ICurrentUser currentUser) : IGitRepositoryClient
{
    private const string ErrorMessage = "Git repository could not be read.";
    private const int HistoryDepth = 128;
    private readonly SemaphoreSlim _credentialGate = new(1);

    public async Task ValidateAsync(GitRepositoryReadRequest request, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            ValidateRequest(request);
            await ResolveAuthorizationAsync(request, ct).ConfigureAwait(false);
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
            if (!string.IsNullOrEmpty(previousCommit) && !GitProcess.IsCommit(previousCommit))
                throw new InvalidOperationException(ErrorMessage);

            var url = GitRepositoryTriggerConfiguration.NormalizeUrl(request.Url);
            var header = await ResolveAuthorizationAsync(request, ct).ConfigureAwait(false);
            var directory = Directory.CreateTempSubdirectory("squid-git-").FullName;
            try
            {
                var reference = "refs/heads/" + request.Branch;
                var remote = await GitProcess.RunAsync(directory, ["ls-remote", "--exit-code", "--heads", "--", url, reference], header, ct).ConfigureAwait(false);
                var matches = remote.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.TrimEnd('\r').Split('\t'))
                    .Where(parts => parts.Length == 2 && parts[1] == reference).ToArray();
                if (matches.Length != 1 || !GitProcess.IsCommit(matches[0][0])) throw new InvalidOperationException(ErrorMessage);
                var remoteHead = matches[0][0];
                if (string.IsNullOrEmpty(previousCommit) || remoteHead.Equals(previousCommit, StringComparison.OrdinalIgnoreCase))
                    return new GitRepositorySnapshot(remoteHead, []);

                await GitProcess.RunAsync(directory, ["init", "--bare", "--template="], header, ct).ConfigureAwait(false);
                // Standard servers need not serve raw unadvertised commit IDs. Fetch a bounded history of the branch.
                await GitProcess.RunAsync(directory, ["fetch", $"--depth={HistoryDepth}", "--no-tags", "--", url, reference], header, ct).ConfigureAwait(false);
                var head = (await GitProcess.RunAsync(directory, ["rev-parse", "--verify", "FETCH_HEAD^{commit}"], header, ct).ConfigureAwait(false)).Output.Trim();
                if (!GitProcess.IsCommit(head)) throw new InvalidOperationException(ErrorMessage);

                var exists = await GitProcess.RunAsync(directory, ["cat-file", "-e", previousCommit + "^{commit}"], header, ct, allowFailure: true).ConfigureAwait(false);
                if (exists.ExitCode != 0)
                    return new GitRepositorySnapshot(head, [], BaselineReset: true);

                var diff = await GitProcess.RunAsync(directory, ["diff", "--name-only", "-z", "--no-renames", previousCommit, head, "--"], header, ct).ConfigureAwait(false);
                return new GitRepositorySnapshot(head, diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries));
            }
            finally
            {
                GitProcess.DeleteTemporaryRepository(directory);
            }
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
            || !GitProcess.IsHttpsRepositoryUrl(request.Url)
            || !GitProcess.IsShortReference(request.Branch))
            throw new ArgumentException(ErrorMessage);
    }

    private async Task<string> ResolveAuthorizationAsync(GitRepositoryReadRequest request, CancellationToken ct)
    {
        if (!request.AccountId.HasValue) return null;

        // Account providers in this scope share a DbContext. Only the remote Git operations run concurrently.
        await _credentialGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await ReadCredentialsAsync(request, ct).ConfigureAwait(false); }
        finally { _credentialGate.Release(); }
    }

    private async Task<string> ReadCredentialsAsync(GitRepositoryReadRequest request, CancellationToken ct)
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
        return "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials.Username + ":" + credentials.Password));
    }

}
