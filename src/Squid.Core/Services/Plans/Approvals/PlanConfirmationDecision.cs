using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Plans;

namespace Squid.Core.Services.Plans.Approvals;

/// <summary>What confirmed a plan that requires a person's confirmation.</summary>
public enum PlanConfirmedBy
{
    /// <summary>Nothing did (or the plan needs none and was never asked): the apply is refused.</summary>
    Nobody,

    /// <summary>The caller's own <c>confirmedPlanId</c> and <c>confirmationMethod</c>.</summary>
    Legacy,

    /// <summary>A person's approval, still to be consumed by taking the token for the first time.</summary>
    ApprovalToConsume,

    /// <summary>A person's approval of a plan already taken: the same execution continues, so it is not consumed again.</summary>
    ApprovalAlreadyTaken
}

/// <summary>Whether a plan that requires confirmation is confirmed. Pure: the apply reads the facts and acts on the answer.</summary>
public static class PlanConfirmationDecision
{
    /// <summary>What an approval is recorded as in the plan-applied event: no caller supplied it.</summary>
    public const string ApprovalMethod = "approval";

    /// <summary>Whether a plan of <paramref name="risk"/> needs a person's confirmation: a High risk one, and for the in-product assistant every one, whatever its risk.</summary>
    public static bool IsRequired(CallerOrigin origin, ChangeRisk risk) => origin == CallerOrigin.Assistant || risk == ChangeRisk.High;

    /// <summary>
    /// A rejection beats everything: the person's no cannot be overridden by the caller's own fields. Otherwise the caller's own fields confirm unless the
    /// in-product assistant calls (it could set them itself); otherwise only a person's approval does: an approved one on a first take, and on a resume
    /// only the consumed one (an approval confirms the one execution that consumed it, never another).
    /// </summary>
    public static PlanConfirmedBy Decide(CallerOrigin origin, bool legacyConfirmed, PlanApprovalStatus? approval, bool resuming)
    {
        if (approval == PlanApprovalStatus.Rejected) return PlanConfirmedBy.Nobody;

        if (legacyConfirmed && origin != CallerOrigin.Assistant) return PlanConfirmedBy.Legacy;

        return (approval, resuming) switch
        {
            (PlanApprovalStatus.Approved, false) => PlanConfirmedBy.ApprovalToConsume,
            (PlanApprovalStatus.Consumed, true) => PlanConfirmedBy.ApprovalAlreadyTaken,
            _ => PlanConfirmedBy.Nobody
        };
    }
}
