using Squid.Core.Services.Plans.Approvals;
using Squid.Message.Commands.Plans;

namespace Squid.Core.Handlers.CommandHandlers.Plans;

public class RejectPlanCommandHandler(IPlanApprovalService approvals) : ICommandHandler<RejectPlanCommand, RejectPlanResponse>
{
    public async Task<RejectPlanResponse> Handle(IReceiveContext<RejectPlanCommand> context, CancellationToken cancellationToken)
    {
        var approval = await approvals.RejectAsync(context.Message.PlanId, cancellationToken).ConfigureAwait(false);

        return new RejectPlanResponse { Data = approval };
    }
}
