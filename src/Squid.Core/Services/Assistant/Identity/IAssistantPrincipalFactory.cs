using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Assistant.Identity.Exceptions;
using Squid.Core.Services.Authentication;
using Squid.Message.Constants;

namespace Squid.Core.Services.Assistant.Identity;

/// <summary>Builds, on the server, the identity the in-product assistant runs a tool as: a person's own, read from their record (never from anything the caller or the model says).</summary>
public interface IAssistantPrincipalFactory : IScopedDependency
{
    /// <summary>
    /// The principal of <paramref name="userId"/>, carrying the claims a JWT sign-in of that user carries but stamped
    /// <see cref="AuthenticationSchemeConstants.AssistantAuthenticationType"/>, so it is never taken for a person's session. Throws for an id that
    /// is not a user, a user that does not exist, is disabled, or is a service or system account; it never answers the internal user.
    /// </summary>
    Task<ClaimsPrincipal> BuildAsync(int userId, CancellationToken ct);
}

public sealed class AssistantPrincipalFactory(IRepository repository) : IAssistantPrincipalFactory
{
    public async Task<ClaimsPrincipal> BuildAsync(int userId, CancellationToken ct)
    {
        EnsureARealUserId(userId);

        var user = await LoadAsync(userId, ct).ConfigureAwait(false);

        EnsureAPersonWhoCanSignIn(user);

        return new ClaimsPrincipal(new ClaimsIdentity(UserSessionClaims.Of(user), AuthenticationSchemeConstants.AssistantAuthenticationType));
    }

    private static void EnsureARealUserId(int userId)
    {
        if (userId <= 0)
            throw new AssistantUserIdInvalidException(userId);
    }

    private async Task<UserAccount> LoadAsync(int userId, CancellationToken ct) =>
        await repository.QueryNoTracking<UserAccount>(u => u.Id == userId).FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? throw new AssistantUserNotFoundException(userId);

    private static void EnsureAPersonWhoCanSignIn(UserAccount user)
    {
        if (user.IsDisabled)
            throw new AssistantUserDisabledException(user.Id);

        if (user.IsService || user.IsSystem || user.Id == CurrentUsers.InternalUser.Id)
            throw new AssistantUserNotAPersonException(user.Id);
    }
}
