using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Identity;
using Squid.Message.Requests.Deployments.Interruption;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Interruption;

public class GetPendingInterruptionsRequestHandler(
    IDeploymentInterruptionService interruptionService,
    IInterruptionAuthorizationService interruptionAuthorization,
    ICurrentUser currentUser) : IRequestHandler<GetPendingInterruptionsRequest, GetPendingInterruptionsResponse>
{
    public async Task<GetPendingInterruptionsResponse> Handle(IReceiveContext<GetPendingInterruptionsRequest> context, CancellationToken cancellationToken)
    {
        var interruptions = await interruptionService.GetPendingInterruptionsAsync(context.Message.ServerTaskId, cancellationToken).ConfigureAwait(false);

        var access = await interruptionAuthorization.GetAccessForEachAsync(interruptions, currentUser.Id, cancellationToken).ConfigureAwait(false);

        return new GetPendingInterruptionsResponse { Interruptions = interruptions.Select((interruption, i) => InterruptionDtoMapper.ToDto(interruption, access[i])).ToList() };
    }
}
