using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Message.Commands.Plans;

/// <summary>The person who previewed a plan declines it: the approval is closed and the plan cannot be applied on it. The same rules as <see cref="ApprovePlanCommand"/>.</summary>
[MessageSummary("Reject a high-risk plan your AI agent previewed.")]
[ChangeRisk(ChangeRisk.Low)]
[HumanOnly]
[InteractiveSessionOnly]
public class RejectPlanCommand : ICommand
{
    public string PlanId { get; set; }
}

public class RejectPlanResponse : SquidResponse<PlanApprovalDto>
{
}
