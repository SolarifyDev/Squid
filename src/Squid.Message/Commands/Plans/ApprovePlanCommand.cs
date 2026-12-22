using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Message.Commands.Plans;

/// <summary>
/// The person who previewed a plan (not their AI agent) approves it after reading the summary Squid built, so the agent's next apply of the same
/// plan needs no confirmation of its own. Only a person signed in interactively may send it, and only for a plan that was previewed under their own
/// user; a plan that expired, was already decided or is not theirs is refused. Approving takes effect once: the apply that takes the plan consumes it.
/// </summary>
[MessageSummary("Approve a high-risk plan your AI agent previewed, so it can be applied.")]
[ChangeRisk(ChangeRisk.Low)]
[HumanOnly]
[InteractiveSessionOnly]
public class ApprovePlanCommand : ICommand
{
    public string PlanId { get; set; }
}

public class ApprovePlanResponse : SquidResponse<PlanApprovalDto>
{
}
