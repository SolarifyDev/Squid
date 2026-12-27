using System.Globalization;
using System.Security.Claims;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Authentication;
using Squid.Message.Constants;

namespace Squid.Core.Services.Identity.Acting;

public interface IActingPrincipalFactory : IScopedDependency
{
    /// <summary>
    /// The identity of the person as it is now, read from the database and never from a cache. Throws <see cref="ActingPersonLostException"/> when the account is gone or disabled, when the API key is gone, disabled, expired or
    /// somebody else's, or when the web sign-in was ended, as by a new password.
    /// </summary>
    Task<ClaimsPrincipal> BuildAsync(ActingPerson person, CancellationToken ct);
}

public sealed class ActingPrincipalFactory(IRepository repository) : IActingPrincipalFactory
{
    public async Task<ClaimsPrincipal> BuildAsync(ActingPerson person, CancellationToken ct)
    {
        var user = await LoadUserAsync(person.UserId, ct).ConfigureAwait(false);
        var identity = person.ApiKeyId is { } keyId ? await OfKeyAsync(user, keyId, ct).ConfigureAwait(false) : OfSignIn(user, person.SignInVersion);

        return new ClaimsPrincipal(identity);
    }

    private async Task<UserAccount> LoadUserAsync(int userId, CancellationToken ct)
    {
        var user = await repository.QueryNoTracking<UserAccount>(u => u.Id == userId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (user == null || user.Id == CurrentUsers.InternalUser.Id) throw new ActingPersonLostException("the account does not exist");
        if (user.IsDisabled) throw new ActingPersonLostException("the account is disabled");

        return user;
    }

    // The key's kind goes with it, so a key of an AI agent stays one for every check that asks.
    private async Task<ClaimsIdentity> OfKeyAsync(UserAccount user, int keyId, CancellationToken ct)
    {
        var key = await repository.QueryNoTracking<UserAccountApiKey>(k => k.Id == keyId && k.UserAccountId == user.Id && !k.IsDisabled).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (key == null) throw new ActingPersonLostException("the API key was revoked");
        if (ApiKeyExpiry.IsExpired(key.ExpiresAt, DateTimeOffset.UtcNow)) throw new ActingPersonLostException("the API key expired");

        return new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Name, user.UserName ?? string.Empty),
            new Claim(SquidClaimTypes.ApiKeyId, key.Id.ToString(CultureInfo.InvariantCulture)),
            new Claim(SquidClaimTypes.ApiKeyKind, key.Kind.ToString())
        ], AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);
    }

    // Under a type of its own: work done later is never taken for a person sitting at a page.
    private static ClaimsIdentity OfSignIn(UserAccount user, int? signInVersion)
    {
        if (signInVersion != user.SignInVersion) throw new ActingPersonLostException("the sign-in was ended, for example by a new password");

        return new ClaimsIdentity(UserSessionClaims.Of(user), AuthenticationSchemeConstants.ActingPersonAuthenticationType);
    }
}
