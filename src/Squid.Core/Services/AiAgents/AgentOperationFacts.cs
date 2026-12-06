using Squid.Core.Services.Messaging;
using Squid.Core.Services.Plans;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;

namespace Squid.Core.Services.AiAgents;

/// <summary>
/// What an AI agent needs to know to send a message, every answer read off the gate's own decision table (<see cref="AgentRiskPolicy.Decide"/>)
/// and what the message declares: the one source of the OpenAPI document's <c>x-squid-agent</c> and of the agent catalog, so neither can drift
/// from what is enforced.
/// <list type="bullet">
/// <item><c>humanOnly</c>: AI agents are always refused (403 HumanOnlyOperation); every other fact then says nothing is possible.</item>
/// <item><c>plannable</c>: it can be an operation of a plan, as <see cref="IPlannableOperations"/> answers.</item>
/// <item><c>planRequired</c>: when sending it directly answers 428 PlanRequired (<see cref="PlanAlways"/>, <see cref="PlanBySpacePolicy"/>,
/// <see cref="PlanWhenTouchingProtectedEnvironment"/>, <see cref="PlanNever"/>), or <see cref="PlanNotAvailable"/> when it would need a plan but cannot be planned (403).</item>
/// <item><c>idempotencyKeyRequired</c>: sending it directly without an <c>Idempotency-Key</c> answers 428 IdempotencyKeyRequired.</item>
/// <item><c>allowedWhenReadOnly</c>: allowed in a space whose agent policy is ReadOnly.</item>
/// </list>
/// </summary>
public static class AgentOperationFacts
{
    public const string PlanAlways = "always";

    public const string PlanBySpacePolicy = "bySpacePolicy";

    public const string PlanWhenTouchingProtectedEnvironment = "whenTouchingProtectedEnvironment";

    public const string PlanNever = "never";

    public const string PlanNotAvailable = "notAvailable";

    public const string ReadKind = "read";

    public const string ChangeKind = "change";

    public const string HowCallRead = "call_read";

    public const string HowPreviewPlan = "preview_plan";

    public const string HowApplyPlan = "apply_plan";

    public const string HowDirect = "direct";

    public static AgentOperationFactsDto Of(Type messageType, IPlannableOperations plannable)
    {
        var humanOnly = MessageMetadata.IsHumanOnly(messageType);
        var facts = DirectFacts(messageType, plannable);

        return new AgentOperationFactsDto
        {
            HumanOnly = humanOnly,
            Plannable = !humanOnly && facts.Kind == AgentCallKind.Direct && facts.Plannable,
            PlanRequired = humanOnly ? PlanNever : PlanRequirement(facts),
            IdempotencyKeyRequired = !humanOnly && KeyRequired(facts),
            AllowedWhenReadOnly = !humanOnly && AgentRiskPolicy.Decide(facts with { Access = AgentAccess.ReadOnly }) == AgentGateVerdict.Allowed
        };
    }

    /// <summary><see cref="ReadKind"/> for a read the gate lets through in a ReadOnly space; <see cref="ChangeKind"/> for everything else, a request that changes state included.</summary>
    public static string KindOf(Type messageType) => AgentRiskPolicy.KindWhenSent(messageType) == AgentCallKind.Read ? ReadKind : ChangeKind;

    /// <summary>How an agent sends it: as a read, through a plan, as the apply of a plan, or only directly on its own route.</summary>
    public static string HowOf(Type messageType, AgentOperationFactsDto facts) => AgentRiskPolicy.KindWhenSent(messageType) switch
    {
        AgentCallKind.Read => HowCallRead,
        AgentCallKind.PlanApply => HowApplyPlan,
        AgentCallKind.Direct when facts.Plannable => HowPreviewPlan,
        _ => HowDirect
    };

    // The message sent by the caller itself in an enabled space, with a key, at its declared risk: the inputs the gate decides a direct call on.
    private static AgentCallFacts DirectFacts(Type messageType, IPlannableOperations plannable)
    {
        var kind = AgentRiskPolicy.KindWhenSent(messageType);
        var risk = AgentRiskPolicy.EffectiveRisk(MessageMetadata.RiskOf(messageType), false);

        return new AgentCallFacts(kind, AgentAccess.Enabled, MediumRiskMode.Plan, risk, kind == AgentCallKind.Direct && plannable.WhyNotPlannable(messageType) == null, true);
    }

    private static string PlanRequirement(AgentCallFacts facts)
    {
        var underPlanMode = AgentRiskPolicy.Decide(facts);
        var underDirectMode = AgentRiskPolicy.Decide(facts with { MediumRiskMode = MediumRiskMode.Direct });
        var whenProtected = AgentRiskPolicy.Decide(facts with { MediumRiskMode = MediumRiskMode.Direct, Risk = ChangeRisk.High });

        if (underDirectMode == AgentGateVerdict.NotAvailable) return PlanNotAvailable;

        if (underDirectMode == AgentGateVerdict.PlanRequired) return PlanAlways;

        if (underPlanMode is AgentGateVerdict.PlanRequired or AgentGateVerdict.NotAvailable) return PlanBySpacePolicy;

        return whenProtected is AgentGateVerdict.PlanRequired or AgentGateVerdict.NotAvailable ? PlanWhenTouchingProtectedEnvironment : PlanNever;
    }

    private static bool KeyRequired(AgentCallFacts facts) => Enum.GetValues<MediumRiskMode>().Any(mode => AgentRiskPolicy.Decide(facts with { MediumRiskMode = mode, HasIdempotencyKey = false }) == AgentGateVerdict.IdempotencyKeyRequired);
}
