using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;

namespace Squid.Core.Services.Git;

public interface IGitCredentialResolver : IScopedDependency
{
    /// <summary>The Git credential of an account of the space, for a caller who may see that space's accounts.</summary>
    Task<GitCredential> ResolveAsync(int accountId, int spaceId, CancellationToken ct);
}

public sealed class GitCredentialResolver(IDeploymentAccountDataProvider accounts, IAuthorizationService authorization, ICurrentUser currentUser) : IGitCredentialResolver
{
    // Hosts that take a token as the password ignore the user name or accept this one. One that wants another needs a Username/Password account.
    private const string TokenUsername = "oauth2";

    public async Task<GitCredential> ResolveAsync(int accountId, int spaceId, CancellationToken ct)
    {
        await EnsureMayUseAccountsAsync(spaceId, ct).ConfigureAwait(false);

        var account = await accounts.GetAccountByIdAsync(accountId, ct).ConfigureAwait(false);

        if (account == null || account.SpaceId != spaceId || IsLimitedToEnvironments(account))
            throw new GitSourceException(GitSourceErrorKind.AccountUnusable);

        return CredentialOf(account) ?? throw new GitSourceException(GitSourceErrorKind.AccountUnusable);
    }

    private async Task EnsureMayUseAccountsAsync(int spaceId, CancellationToken ct)
    {
        if (currentUser.IsInternal) return;

        if (currentUser.Id is not { } userId)
            throw new PermissionDeniedException(Permission.AccountView, "User identity not resolved.");

        await authorization.EnsurePermissionAsync(new PermissionCheckRequest { UserId = userId, Permission = Permission.AccountView, SpaceId = spaceId }, ct).ConfigureAwait(false);
    }

    // Reading source happens before an environment is chosen, so a limit to some environments cannot be honoured: refuse instead of ignoring it.
    private static bool IsLimitedToEnvironments(DeploymentAccount account)
    {
        if (string.IsNullOrEmpty(account.EnvironmentIds)) return false;

        try { return JsonSerializer.Deserialize<int[]>(account.EnvironmentIds) is not { Length: 0 }; }
        catch (JsonException) { return true; }
    }

    private static GitCredential CredentialOf(DeploymentAccount account) => DeploymentAccountCredentialsConverter.Deserialize(account.AccountType, account.Credentials) switch
    {
        UsernamePasswordCredentials c when IsUsername(c.Username) && !string.IsNullOrEmpty(c.Password) => new GitCredential(c.Username, c.Password),
        TokenCredentials c when !string.IsNullOrWhiteSpace(c.Token) => new GitCredential(TokenUsername, c.Token.Trim()),
        _ => null
    };

    // In basic authentication the first colon ends the user name.
    private static bool IsUsername(string username) => !string.IsNullOrEmpty(username) && !username.Contains(':') && !username.Any(char.IsControl);
}
