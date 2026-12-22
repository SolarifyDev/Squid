using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Squid.Core.Services.Account;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums;

namespace Squid.Core.Handlers.CommandHandlers.Account;

public class ChangePasswordCommandHandler(
    IAccountService accountService,
    ICurrentUser currentUser,
    IAuthorizationService authorizationService,
    ICallerOriginAccessor callerOrigin,
    IHttpContextAccessor httpContextAccessor = null) : ICommandHandler<ChangePasswordCommand, ChangePasswordResponse>
{
    private const string MappedAuthMethodClaimType = "http://schemas.microsoft.com/claims/authnmethodsreferences";

    public async Task<ChangePasswordResponse> Handle(IReceiveContext<ChangePasswordCommand> context, CancellationToken cancellationToken)
    {
        var userId = context.Message.UserId;
        var isSelf = currentUser.Id == userId;

        if (!isSelf)
        {
            await authorizationService.EnsurePermissionAsync(
                new PermissionCheckRequest { UserId = currentUser.Id!.Value, Permission = Permission.UserEdit }, cancellationToken).ConfigureAwait(false);
        }

        var currentMfa = isSelf && callerOrigin.IsInteractiveSession
            ? TryExtractVerifiedMfa(httpContextAccessor?.HttpContext?.User)
            : null;

        var signIn = currentMfa != null
            ? await accountService.ChangePasswordAsync(userId, context.Message.CurrentPassword, context.Message.NewPassword, isSelf, currentMfa, cancellationToken).ConfigureAwait(false)
            : await accountService.ChangePasswordAsync(userId, context.Message.CurrentPassword, context.Message.NewPassword, isSelf, cancellationToken).ConfigureAwait(false);

        return new ChangePasswordResponse { Data = callerOrigin.IsInteractiveSession ? signIn : null };
    }

    private static VerifiedMfaSession TryExtractVerifiedMfa(ClaimsPrincipal principal)
    {
        if (principal == null) return null;

        var hasMfa = principal.Claims.Any(c =>
            (string.Equals(c.Type, SquidClaimTypes.AuthMethod, StringComparison.Ordinal)
                || string.Equals(c.Type, MappedAuthMethodClaimType, StringComparison.Ordinal))
            && string.Equals(c.Value, AuthMethodValues.Mfa, StringComparison.OrdinalIgnoreCase));

        if (!hasMfa) return null;

        var factorType = principal.FindFirst(SquidClaimTypes.MfaFactor)?.Value;
        if (string.IsNullOrWhiteSpace(factorType))
            factorType = MfaFactorTypes.Totp;

        var policyVersion = long.TryParse(principal.FindFirst(SquidClaimTypes.MfaPolicyVersion)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedVersion)
            ? parsedVersion
            : 0L;

        var authTime = long.TryParse(principal.FindFirst(SquidClaimTypes.AuthTime)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var unixSeconds)
            ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds)
            : DateTimeOffset.UtcNow;

        return new VerifiedMfaSession(factorType, authTime, policyVersion);
    }
}
