using Squid.Core.Services.Plans.Approvals;
using Squid.Message.Commands.Plans;

namespace Squid.Core.Handlers.CommandHandlers.Plans;

public class ApprovePlanCommandHandler(IPlanApprovalService approvals) : ICommandHandler<ApprovePlanCommand, ApprovePlanResponse>
{
    public async Task<ApprovePlanResponse> Handle(IReceiveContext<ApprovePlanCommand> context, CancellationToken cancellationToken)
    {
        var approval = await approvals.ApproveAsync(context.Message.PlanId, cancellationToken).ConfigureAwait(false);

        return new ApprovePlanResponse { Data = approval };
    }
}
