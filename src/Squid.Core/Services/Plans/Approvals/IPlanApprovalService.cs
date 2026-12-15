using Squid.Message.Models.Plans;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.Core.Services.Plans.Approvals;

/// <summary>
/// What a person does with the plans their AI agent previewed that need their approval: list them, approve one, reject one. Only a person signed in
/// interactively (the caller origin says so), and only their own plans: another person's plan is answered as not found. A decision is made once and
/// only while the plan's token lives. No coupling to Mediator, ASP.NET or Hangfire.
/// </summary>
public interface IPlanApprovalService : IScopedDependency
{
    Task<PagedResult<PlanApprovalDto>> ListPendingAsync(int spaceId, PagedRequest page, CancellationToken ct);

    Task<PlanApprovalDto> ApproveAsync(string planId, CancellationToken ct);

    Task<PlanApprovalDto> RejectAsync(string planId, CancellationToken ct);
}
