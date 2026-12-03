using Squid.Message.Attributes;
using Squid.Message.Commands.Plans;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;

namespace Squid.Core.Services.AiAgents;

/// <summary>
/// The decision table of the AI-agent risk gate, as a pure function of <see cref="AgentCallFacts"/>. Only AI-agent calls are ever decided;
/// every other caller is never gated by risk.
/// <list type="bullet">
/// <item>Disabled space: everything refused, reads included.</item>
/// <item>A read (plan previews included) is allowed.</item>
/// <item>ReadOnly space: every change refused, the apply of a plan and its operations included, and a request that changes state (<c>[ChangesState]</c>).</item>
/// <item>The apply of a plan, an operation the plan driver runs, and an operation previewed in a dry run are allowed: the plan carries their risk.</item>
/// <item>A direct change that is High, or Medium where the space requires a plan, needs a plan (428 PlanRequired); one that cannot be planned is not available to AI agents (403).</item>
/// <item>Any other direct change needs an Idempotency-Key (428 IdempotencyKeyRequired).</item>
/// </list>
/// </summary>
public static class AgentRiskPolicy
{
    public static AgentGateVerdict Decide(AgentCallFacts facts)
    {
        if (facts.Access == AgentAccess.Disabled) return AgentGateVerdict.AccessDisabled;

        if (facts.Kind == AgentCallKind.Read) return AgentGateVerdict.Allowed;

        if (facts.Access == AgentAccess.ReadOnly) return AgentGateVerdict.WritesDisabled;

        if (facts.Kind != AgentCallKind.Direct) return AgentGateVerdict.Allowed;

        if (RequiresPlan(facts.Risk, facts.MediumRiskMode)) return facts.Plannable ? AgentGateVerdict.PlanRequired : AgentGateVerdict.NotAvailable;

        return facts.HasIdempotencyKey ? AgentGateVerdict.Allowed : AgentGateVerdict.IdempotencyKeyRequired;
    }

    /// <summary>
    /// Whether touching a protected environment could change the decision: only for a direct change the space would otherwise let through, since
    /// one that already needs a plan, or is refused, or is not direct, decides the same whatever it touches. The gate only looks it up then.
    /// </summary>
    public static bool DependsOnProtection(AgentCallFacts facts) => facts.Access == AgentAccess.Enabled && facts.Kind == AgentCallKind.Direct && !RequiresPlan(facts.Risk, facts.MediumRiskMode);

    /// <summary>The risk an AI agent's change weighs: the declared tier (High when none is declared: unknown must not mean safe), High when it touches a protected environment. Never lowered.</summary>
    public static ChangeRisk EffectiveRisk(ChangeRisk? declared, bool touchesProtectedEnvironment) => touchesProtectedEnvironment ? ChangeRisk.High : declared ?? ChangeRisk.High;

    /// <summary>How a message of <paramref name="messageType"/> counts when a caller sends it itself: a read, the apply of a plan, or a direct change. Only the server's plan driver and dry runs make one anything else.</summary>
    public static AgentCallKind KindWhenSent(Type messageType)
    {
        if (!typeof(ICommand).IsAssignableFrom(messageType)) return messageType.IsDefined(typeof(ChangesStateAttribute), true) ? AgentCallKind.StateChangingRead : AgentCallKind.Read;

        return messageType == typeof(ApplyPlanCommand) ? AgentCallKind.PlanApply : AgentCallKind.Direct;
    }

    private static bool RequiresPlan(ChangeRisk risk, MediumRiskMode mode) => risk == ChangeRisk.High || (risk == ChangeRisk.Medium && mode == MediumRiskMode.Plan);
}
