using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.Core.Services.Plans.Approvals;

/// <inheritdoc cref="IPlanApprovalService"/>
public sealed class PlanApprovalService(IPlanApprovals approvals, ICallerOriginAccessor origin, ICurrentUser currentUser) : IPlanApprovalService
{
    public async Task<PagedResult<PlanApprovalDto>> ListPendingAsync(int spaceId, PagedRequest page, CancellationToken ct)
    {
        var userId = EnsureInteractiveUser(nameof(ListPendingAsync));

        return await approvals.ListPendingAsync(userId, spaceId, page, ct).ConfigureAwait(false);
    }

    public Task<PlanApprovalDto> ApproveAsync(string planId, CancellationToken ct) => DecideAsync(planId, PlanApprovalStatus.Approved, ct);

    public Task<PlanApprovalDto> RejectAsync(string planId, CancellationToken ct) => DecideAsync(planId, PlanApprovalStatus.Rejected, ct);

    private async Task<PlanApprovalDto> DecideAsync(string planId, PlanApprovalStatus decision, CancellationToken ct)
    {
        var userId = EnsureInteractiveUser(decision.ToString());

        if (!await approvals.DecideAsync(planId, userId, decision, ct).ConfigureAwait(false))
            await ExplainRefusalAsync(planId, userId, ct).ConfigureAwait(false);

        return await approvals.GetAsync(planId, userId, ct).ConfigureAwait(false);
    }

    // The compare-and-set said no: why is read afterwards, never decided from. Only the caller's own row is read, so another person's plan is not found.
    private async Task ExplainRefusalAsync(string planId, int userId, CancellationToken ct)
    {
        var status = await approvals.FindAsync(planId, userId, ct).ConfigureAwait(false);

        if (status == null)
            throw new PlanApprovalNotFoundException(planId);

        if (status != PlanApprovalStatus.Pending)
            throw new PlanApprovalAlreadyDecidedException(planId, status.Value);

        throw new PlanApprovalExpiredException(planId);
    }

    private int EnsureInteractiveUser(string operation)
    {
        if (!origin.IsInteractiveSession)
            throw new InteractiveSessionRequiredException(operation);

        return currentUser.Id ?? throw new InteractiveSessionRequiredException(operation);
    }
}
