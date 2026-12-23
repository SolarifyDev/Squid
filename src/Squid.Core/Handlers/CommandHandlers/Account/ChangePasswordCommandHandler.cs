using Microsoft.AspNetCore.Http;
using Squid.Core.Services.Account;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Account;
using Squid.Message.Enums;

namespace Squid.Core.Handlers.CommandHandlers.Account;

public class ChangePasswordCommandHandler(
    IAccountService accountService,
    ICurrentUser currentUser,
    IAuthorizationService authorizationService,
    ICallerOriginAccessor callerOrigin,
    IHttpContextAccessor httpContextAccessor = null) : ICommandHandler<ChangePasswordCommand, ChangePasswordResponse>
{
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
            ? AuthMethodClaims.TryExtractVerifiedMfa(httpContextAccessor?.HttpContext?.User)
            : null;

        var signIn = currentMfa != null
            ? await accountService.ChangePasswordAsync(userId, context.Message.CurrentPassword, context.Message.NewPassword, isSelf, currentMfa, cancellationToken).ConfigureAwait(false)
            : await accountService.ChangePasswordAsync(userId, context.Message.CurrentPassword, context.Message.NewPassword, isSelf, cancellationToken).ConfigureAwait(false);

        return new ChangePasswordResponse { Data = callerOrigin.IsInteractiveSession ? signIn : null };
    }
}
