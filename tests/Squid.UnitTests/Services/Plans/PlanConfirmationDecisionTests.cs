using Squid.Core.Services.Plans.Approvals;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Plans;

namespace Squid.UnitTests.Services.Plans;

/// <summary>Who confirms a plan that requires a person's confirmation: the caller's own fields (unless the in-product assistant calls) or a person's approval.</summary>
public class PlanConfirmationDecisionTests
{
    [Theory]
    // The caller's own fields keep confirming for everyone but the assistant, whatever approval exists.
    [InlineData(CallerOrigin.None, true, null, false, PlanConfirmedBy.Legacy)]
    [InlineData(CallerOrigin.AiAgentKey, true, null, false, PlanConfirmedBy.Legacy)]
    [InlineData(CallerOrigin.Mcp, true, PlanApprovalStatus.Approved, false, PlanConfirmedBy.Legacy)]
    [InlineData(CallerOrigin.None, true, null, true, PlanConfirmedBy.Legacy)]
    // The assistant could set them itself: only an approval counts.
    [InlineData(CallerOrigin.Assistant, true, null, false, PlanConfirmedBy.Nobody)]
    [InlineData(CallerOrigin.Assistant, true, PlanApprovalStatus.Pending, false, PlanConfirmedBy.Nobody)]
    [InlineData(CallerOrigin.Assistant, true, PlanApprovalStatus.Approved, false, PlanConfirmedBy.ApprovalToConsume)]
    [InlineData(CallerOrigin.Assistant, false, PlanApprovalStatus.Approved, false, PlanConfirmedBy.ApprovalToConsume)]
    // A first take consumes an approved approval, and nothing else.
    [InlineData(CallerOrigin.AiAgentKey, false, PlanApprovalStatus.Approved, false, PlanConfirmedBy.ApprovalToConsume)]
    [InlineData(CallerOrigin.AiAgentKey, false, null, false, PlanConfirmedBy.Nobody)]
    [InlineData(CallerOrigin.AiAgentKey, false, PlanApprovalStatus.Pending, false, PlanConfirmedBy.Nobody)]
    [InlineData(CallerOrigin.AiAgentKey, false, PlanApprovalStatus.Rejected, false, PlanConfirmedBy.Nobody)]
    [InlineData(CallerOrigin.AiAgentKey, false, PlanApprovalStatus.Consumed, false, PlanConfirmedBy.Nobody)]
    // A resumed plan continues the execution the approval was consumed for: approved or consumed confirm it, without consuming again.
    [InlineData(CallerOrigin.Assistant, false, PlanApprovalStatus.Consumed, true, PlanConfirmedBy.ApprovalAlreadyTaken)]
    [InlineData(CallerOrigin.AiAgentKey, false, PlanApprovalStatus.Approved, true, PlanConfirmedBy.Nobody)]      // never spent: it confirms no execution
    [InlineData(CallerOrigin.Assistant, false, PlanApprovalStatus.Approved, true, PlanConfirmedBy.Nobody)]
    [InlineData(CallerOrigin.Assistant, true, PlanApprovalStatus.Approved, true, PlanConfirmedBy.Nobody)]
    [InlineData(CallerOrigin.Mcp, true, PlanApprovalStatus.Approved, true, PlanConfirmedBy.Legacy)]
    [InlineData(CallerOrigin.AiAgentKey, false, PlanApprovalStatus.Pending, true, PlanConfirmedBy.Nobody)]
    [InlineData(CallerOrigin.AiAgentKey, false, PlanApprovalStatus.Rejected, true, PlanConfirmedBy.Nobody)]
    [InlineData(CallerOrigin.AiAgentKey, false, null, true, PlanConfirmedBy.Nobody)]
    public void Decide_FollowsTheMatrix(CallerOrigin origin, bool legacyConfirmed, PlanApprovalStatus? approval, bool resuming, PlanConfirmedBy expected)
    {
        PlanConfirmationDecision.Decide(origin, legacyConfirmed, approval, resuming).ShouldBe(expected);
    }

    // A rejection beats the caller's own fields, whatever the origin and whether or not the plan is resumed.
    [Theory]
    [InlineData(CallerOrigin.None)]
    [InlineData(CallerOrigin.AiAgentKey)]
    [InlineData(CallerOrigin.Mcp)]
    [InlineData(CallerOrigin.Assistant)]
    public void ARejectedApproval_IsNeverConfirmed(CallerOrigin origin)
    {
        foreach (var legacy in new[] { true, false })
            foreach (var resuming in new[] { true, false })
                PlanConfirmationDecision.Decide(origin, legacy, PlanApprovalStatus.Rejected, resuming).ShouldBe(PlanConfirmedBy.Nobody);
    }

    // Whether a plan needs a person at all: only High does, except that every change the in-product assistant applies does.
    [Theory]
    [InlineData(CallerOrigin.None, ChangeRisk.Low, false)]
    [InlineData(CallerOrigin.None, ChangeRisk.Medium, false)]
    [InlineData(CallerOrigin.None, ChangeRisk.High, true)]
    [InlineData(CallerOrigin.AiAgentKey, ChangeRisk.Low, false)]
    [InlineData(CallerOrigin.AiAgentKey, ChangeRisk.Medium, false)]
    [InlineData(CallerOrigin.AiAgentKey, ChangeRisk.High, true)]
    [InlineData(CallerOrigin.Mcp, ChangeRisk.Low, false)]
    [InlineData(CallerOrigin.Mcp, ChangeRisk.Medium, false)]
    [InlineData(CallerOrigin.Mcp, ChangeRisk.High, true)]
    [InlineData(CallerOrigin.Assistant, ChangeRisk.Low, true)]
    [InlineData(CallerOrigin.Assistant, ChangeRisk.Medium, true)]
    [InlineData(CallerOrigin.Assistant, ChangeRisk.High, true)]
    public void IsRequired_FollowsTheMatrix(CallerOrigin origin, ChangeRisk risk, bool expected)
    {
        PlanConfirmationDecision.IsRequired(origin, risk).ShouldBe(expected);
    }

    [Fact]
    public void ApprovalMethod_IsPinned()
    {
        PlanConfirmationDecision.ApprovalMethod.ShouldBe("approval");
    }

    [Fact]
    public void PlanApprovalStatus_Values_ArePersistedAndNeverRenumbered()
    {
        ((short)PlanApprovalStatus.Pending, (short)PlanApprovalStatus.Approved, (short)PlanApprovalStatus.Rejected, (short)PlanApprovalStatus.Consumed).ShouldBe(((short)1, (short)2, (short)3, (short)4));
    }
}
