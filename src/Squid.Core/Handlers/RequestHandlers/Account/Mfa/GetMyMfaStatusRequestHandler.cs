using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Identity;
using Squid.Message.Requests.Account;

namespace Squid.Core.Handlers.RequestHandlers.Account.Mfa;

public class GetMyMfaStatusRequestHandler(IMfaService mfaService, ICurrentUser currentUser)
    : IRequestHandler<GetMyMfaStatusRequest, GetMyMfaStatusResponse>
{
    public async Task<GetMyMfaStatusResponse> Handle(IReceiveContext<GetMyMfaStatusRequest> context, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(GetMyMfaStatusRequest));
        var data = await mfaService.GetMyStatusAsync(userId, cancellationToken).ConfigureAwait(false);

        return new GetMyMfaStatusResponse { Data = data };
    }
}
