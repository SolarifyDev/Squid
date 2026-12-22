using System.Security.Claims;
using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Constants;

namespace Squid.Core.Services.Authentication;

/// <summary>The claims a user carries in a JWT sign-in (all but the token's own id): the one place they are named, so every identity built for a user reads the same as the one a login produces.</summary>
public static class UserSessionClaims
{
    public static List<Claim> Of(UserAccount userAccount) =>
    [
        new(ClaimTypes.NameIdentifier, userAccount.Id.ToString()),
        new(ClaimTypes.Name, userAccount.UserName),
        new("display_name", userAccount.DisplayName ?? userAccount.UserName),
        new("is_system", userAccount.IsSystem.ToString().ToLowerInvariant()),
        new(SquidClaimTypes.SignInVersion, userAccount.SignInVersion.ToString())
    ];
}
