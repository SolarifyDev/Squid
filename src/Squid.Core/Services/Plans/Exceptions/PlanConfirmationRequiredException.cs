using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>
/// The plan requires a person's confirmation (High risk) and the apply did not confirm it. Carries the plan's summary for the AI agent to show
/// in its own harness; once a person confirms, the agent sends the same apply again with <c>confirmedPlanId</c> set to <see cref="PlanConfirmationDto.PlanId"/>
/// and <c>confirmationMethod</c> saying how it was confirmed. Nothing ran and the token is still unused.
/// </summary>
public sealed class PlanConfirmationRequiredException(PlanConfirmationDto confirmation) : InvalidOperationException($"Plan {confirmation.PlanId} requires a person's confirmation: {HowOf(confirmation)}")
{
    public const string ErrorKind = "ConfirmationRequired";

    private static string HowOf(PlanConfirmationDto confirmation) => confirmation.OnlyInSquid ? "a person has to approve it in Squid, then send the same apply again" : "show its summary, then send the apply again with confirmedPlanId and confirmationMethod";

    public PlanConfirmationDto Confirmation { get; } = confirmation;
}
