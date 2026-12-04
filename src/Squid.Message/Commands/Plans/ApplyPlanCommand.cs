using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Message.Commands.Plans;

/// <summary>
/// Applies a previewed plan: the same <see cref="Operations"/> (and space) the preview was sent, with the <see cref="Token"/> it issued. Nothing
/// runs unless the token is valid for the caller, the request is exactly the one previewed, the resources it names are unchanged and the token
/// was never applied before. A plan that requires confirmation (High risk) also needs <see cref="ConfirmedPlanId"/> set to the plan's id and
/// <see cref="ConfirmationMethod"/> saying how a person confirmed it (for example <c>harness-prompt</c>, <c>elicitation</c>, <c>resend</c>).
/// The operations then run in order, each as its own call through the whole pipeline as the caller, each saved on its own; the first failure
/// stops the plan. Declares no permission and a Low risk of its own: every operation is authorized as the caller, and the plan's real risk is
/// the one its token carries. Applying the same token again (the same caller and request, before it expires) resumes it: every operation is
/// sent again with its own idempotency key, so one that completed answers its first result instead of running twice.
/// </summary>
[MessageSummary("Apply a previewed plan, running its operations in order as the caller.")]
[ChangeRisk(ChangeRisk.Low)]
[NotPlannable("applies another plan; plan its operations instead")]
public class ApplyPlanCommand : ICommand, ISpaceScoped
{
    public const int MaxConfirmationMethodLength = 64;

    public int? SpaceId { get; set; }

    public List<PlanOperationDto> Operations { get; set; } = [];

    [SecretField] public string Token { get; set; }

    public string ConfirmedPlanId { get; set; }

    public string ConfirmationMethod { get; set; }
}

public class ApplyPlanResponse : SquidResponse<ApplyPlanResultDto>
{
}
