using Squid.Core.Services.Plans.Approvals;
using Squid.Message.Requests.Plans;

namespace Squid.Core.Handlers.RequestHandlers.Plans;

public class ListPendingPlanApprovalsRequestHandler(IPlanApprovalService approvals) : IRequestHandler<ListPendingPlanApprovalsRequest, ListPendingPlanApprovalsResponse>
{
    public async Task<ListPendingPlanApprovalsResponse> Handle(IReceiveContext<ListPendingPlanApprovalsRequest> context, CancellationToken cancellationToken)
    {
        var pending = await approvals.ListPendingAsync(context.Message.SpaceId ?? 0, context.Message, cancellationToken).ConfigureAwait(false);

        return new ListPendingPlanApprovalsResponse { Data = pending };
    }
}
