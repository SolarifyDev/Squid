using Squid.Message.Attributes;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Message.Requests.Plans;

/// <summary>One page of the plans of the caller in a space that wait for their approval and have not expired, newest first, each with the summary the server built when the apply was refused. A read, so it carries no caller attribute; the service answers only a person signed in interactively.</summary>
[MessageSummary("List the high-risk plans waiting for your approval.")]
public class ListPendingPlanApprovalsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListPendingPlanApprovalsResponse : SquidResponse<PagedResult<PlanApprovalDto>>
{
}
