using System.Linq;
using Squid.Core.Services.AiAgents;
using Squid.Core.Settings.AiAgents;
using Squid.Message.Commands.Plans;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;
using Squid.Message.Requests.Plans;

namespace Squid.UnitTests.Services.AiAgents;

/// <summary>Every cell of the AI-agent decision table: each call kind under each access mode, each risk under each Medium mode, with and without a key, plannable or not.</summary>
public class AgentRiskPolicyTests
{
    public static IEnumerable<object[]> EveryCombination()
    {
        foreach (var kind in Enum.GetValues<AgentCallKind>())
        foreach (var access in Enum.GetValues<AgentAccess>())
        foreach (var mode in Enum.GetValues<MediumRiskMode>())
        foreach (var risk in Enum.GetValues<ChangeRisk>())
        foreach (var plannable in new[] { true, false })
        foreach (var key in new[] { true, false })
            yield return [kind, access, mode, risk, plannable, key];
    }

    [Theory]
    [MemberData(nameof(EveryCombination))]
    public void Decide_FollowsTheTable(AgentCallKind kind, AgentAccess access, MediumRiskMode mode, ChangeRisk risk, bool plannable, bool key)
    {
        var verdict = AgentRiskPolicy.Decide(new AgentCallFacts(kind, access, mode, risk, plannable, key));

        verdict.ShouldBe(Expected(kind, access, mode, risk, plannable, key));
    }

    // Written as the table reads, row by row, independently of the implementation's order of checks.
    private static AgentGateVerdict Expected(AgentCallKind kind, AgentAccess access, MediumRiskMode mode, ChangeRisk risk, bool plannable, bool key)
    {
        if (access == AgentAccess.Disabled) return AgentGateVerdict.AccessDisabled;
        if (kind == AgentCallKind.Read) return AgentGateVerdict.Allowed;
        if (access == AgentAccess.ReadOnly) return AgentGateVerdict.WritesDisabled;
        if (kind is AgentCallKind.PlanApply or AgentCallKind.PlanOperation or AgentCallKind.Previewed or AgentCallKind.StateChangingRead) return AgentGateVerdict.Allowed;

        var needsPlan = risk == ChangeRisk.High || (risk == ChangeRisk.Medium && mode == MediumRiskMode.Plan);

        if (needsPlan) return plannable ? AgentGateVerdict.PlanRequired : AgentGateVerdict.NotAvailable;

        return key ? AgentGateVerdict.Allowed : AgentGateVerdict.IdempotencyKeyRequired;
    }

    [Theory]
    [InlineData(ChangeRisk.Low, false, ChangeRisk.Low)]
    [InlineData(ChangeRisk.Medium, false, ChangeRisk.Medium)]
    [InlineData(ChangeRisk.High, false, ChangeRisk.High)]
    [InlineData(null, false, ChangeRisk.High)]   // no tier declared: unknown must not mean safe
    [InlineData(ChangeRisk.Low, true, ChangeRisk.High)]
    [InlineData(ChangeRisk.Medium, true, ChangeRisk.High)]
    [InlineData(ChangeRisk.High, true, ChangeRisk.High)]   // only raised, never lowered
    public void EffectiveRisk_IsTheDeclaredTier_RaisedToHighByAProtectedEnvironment(ChangeRisk? declared, bool touchesProtected, ChangeRisk expected)
    {
        AgentRiskPolicy.EffectiveRisk(declared, touchesProtected).ShouldBe(expected);
    }

    [Theory]
    [MemberData(nameof(EveryCombination))]
    public void DependsOnProtection_OnlyWhenRaisingToHighWouldChangeTheVerdict(AgentCallKind kind, AgentAccess access, MediumRiskMode mode, ChangeRisk risk, bool plannable, bool key)
    {
        var facts = new AgentCallFacts(kind, access, mode, risk, plannable, key);
        var changes = AgentRiskPolicy.Decide(facts) != AgentRiskPolicy.Decide(facts with { Risk = ChangeRisk.High });

        if (changes) AgentRiskPolicy.DependsOnProtection(facts).ShouldBeTrue("the gate must look protection up whenever it could change the answer");
    }

    [Theory]
    [InlineData(typeof(CreatePlanRequest), AgentCallKind.Read)]
    [InlineData(typeof(ApplyPlanCommand), AgentCallKind.PlanApply)]
    [InlineData(typeof(Squid.Message.Requests.OctopusImport.GetOctopusImportPreviewRequest), AgentCallKind.StateChangingRead)]
    [InlineData(typeof(Squid.Message.Commands.Deployments.Environment.CreateEnvironmentCommand), AgentCallKind.Direct)]
    public void KindWhenSent_ReadsAndTheApplyOfAPlanAreTheirOwnKind(Type messageType, AgentCallKind expected)
    {
        AgentRiskPolicy.KindWhenSent(messageType).ShouldBe(expected);
    }

    // Which request handlers write cannot be told from the outside, so the requests known to change state are pinned: a new one is marked on purpose.
    [Fact]
    public void RequestsThatChangeState_AreExactlyTheListed()
    {
        var marked = typeof(Squid.Message.Attributes.MessageSummaryAttribute).Assembly.GetTypes().Where(t => t.IsDefined(typeof(Squid.Message.Attributes.ChangesStateAttribute), true)).Select(t => t.Name).Order(StringComparer.Ordinal);

        marked.ShouldBe(["GetOctopusImportPreviewRequest"]);
    }

    [Fact]
    public void Defaults_AgentsEnabled_MediumThroughAPlan()
    {
        var setting = new AgentPolicySetting();

        setting.DefaultAgentAccess.ShouldBe(AgentAccess.Enabled);
        setting.DefaultMediumRiskMode.ShouldBe(MediumRiskMode.Plan);
    }

    [Fact]
    public void PersistedEnumValues_ArePinned()
    {
        Enum.GetValues<AgentAccess>().Select(v => (short)v).ShouldBe(new short[] { 1, 2, 3 });
        ((short)AgentAccess.Enabled).ShouldBe((short)1);
        ((short)AgentAccess.ReadOnly).ShouldBe((short)2);
        ((short)AgentAccess.Disabled).ShouldBe((short)3);
        ((short)MediumRiskMode.Plan).ShouldBe((short)1);
        ((short)MediumRiskMode.Direct).ShouldBe((short)2);
    }
}
