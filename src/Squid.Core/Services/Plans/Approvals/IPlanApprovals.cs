using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.Core.Services.Plans.Approvals;

/// <summary>
/// The <c>plan_approval</c> table: one row per plan token whose apply was refused for want of a person's confirmation. Every write is one
/// compare-and-set statement committed at once on a connection of its own (as <see cref="IAppliedPlans"/>), so concurrent callers never both win a
/// row. Consuming an approval is not here: it shares a transaction with taking the token (<see cref="IAppliedPlans.TryTakeApprovedAsync"/>).
/// </summary>
public interface IPlanApprovals : IScopedDependency
{
    /// <summary>Records the plan as waiting for its person's approval with the summary built for them, who asked for it and, for the assistant, which run. A row that exists in any state is left exactly as it is.</summary>
    Task RecordPendingAsync(PlanTokenPayload token, PlanConfirmationDto confirmation, PlanApprovalRequesterDto requester, Guid? runId, CancellationToken ct);

    /// <summary>The status of the approval of <paramref name="planId"/> that belongs to <paramref name="userId"/>; null when there is none (or it belongs to someone else).</summary>
    Task<PlanApprovalStatus?> FindAsync(string planId, int userId, CancellationToken ct);

    /// <summary>Moves a pending, unexpired approval of <paramref name="userId"/> to <paramref name="decision"/> (Approved or Rejected); false when it was not pending, expired, or not theirs. When the approval was asked for by an assistant run that is waiting for it, that run is queued again in the same transaction as the decision.</summary>
    Task<bool> DecideAsync(string planId, int userId, PlanApprovalStatus decision, CancellationToken ct);

    /// <summary>The approval as stored; null when there is none (or it belongs to someone else).</summary>
    Task<PlanApprovalDto> GetAsync(string planId, int userId, CancellationToken ct);

    /// <summary>One page of the unexpired pending approvals of <paramref name="userId"/> in <paramref name="spaceId"/>, newest first, with how many there are in all.</summary>
    Task<PagedResult<PlanApprovalDto>> ListPendingAsync(int userId, int spaceId, PagedRequest page, CancellationToken ct);

    /// <summary>Deletes every approval whose token expired more than the idempotency retention ago; answers how many.</summary>
    Task<int> PurgeExpiredAsync(CancellationToken ct);
}
