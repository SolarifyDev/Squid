using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Approvals;

/// <summary>
/// What a person does with the plans their AI agent previewed that need their approval: list them, approve one, reject one. Only a person signed in
/// interactively (the caller origin says so), and only their own plans: another person's plan is answered as not found. A decision is made once and
/// only while the plan's token lives. No coupling to Mediator, ASP.NET or Hangfire.
/// </summary>
public interface IPlanApprovalService : IScopedDependency
{
    Task<List<PlanApprovalDto>> ListPendingAsync(int spaceId, CancellationToken ct);

    Task<PlanApprovalDto> ApproveAsync(string planId, CancellationToken ct);

    Task<PlanApprovalDto> RejectAsync(string planId, CancellationToken ct);
}
