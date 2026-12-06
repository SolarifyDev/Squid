using Squid.Core.Services.AiAgents;
using Squid.Core.Validators.AiAgents;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Plans;
using Squid.Message.Models.AiAgents;
using Squid.Message.Requests.AiAgents;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.OctopusImport;

namespace Squid.UnitTests.Services.AiAgents.Contract;

/// <summary>
/// The literals of the agent contract are read by MCP tools, skills and third-party agents: renaming one breaks them silently, so each is pinned.
/// And how each kind of message is classified: a read, a change made through a plan, the apply of a plan, or one sent only directly.
/// </summary>
public class AgentContractPinsTests
{
    [Fact]
    public void ContractVersion_IsPinned()
    {
        AgentContextDto.CurrentContractVersion.ShouldBe(2);
    }

    [Fact]
    public void ContractLiterals_ArePinned()
    {
        (AgentOperationFacts.ReadKind, AgentOperationFacts.ChangeKind, SearchOperationsRequest.AnyKind).ShouldBe(("read", "change", "any"));
        (AgentOperationFacts.HowCallRead, AgentOperationFacts.HowPreviewPlan, AgentOperationFacts.HowApplyPlan, AgentOperationFacts.HowDirect).ShouldBe(("call_read", "preview_plan", "apply_plan", "direct"));
        (AgentOperationFacts.PlanAlways, AgentOperationFacts.PlanBySpacePolicy, AgentOperationFacts.PlanWhenTouchingProtectedEnvironment, AgentOperationFacts.PlanNever, AgentOperationFacts.PlanNotAvailable).ShouldBe(("always", "bySpacePolicy", "whenTouchingProtectedEnvironment", "never", "notAvailable"));
    }

    [Theory]
    [InlineData(typeof(GetEnvironmentRequest), "read", "call_read")]
    [InlineData(typeof(GetOctopusImportPreviewRequest), "change", "direct")]
    [InlineData(typeof(UpdateEnvironmentCommand), "change", "preview_plan")]
    [InlineData(typeof(ApplyPlanCommand), "change", "apply_plan")]
    public void AMessage_IsClassifiedByHowTheGateCountsIt(Type message, string kind, string how)
    {
        var facts = AgentOperationFacts.Of(message, new Squid.Core.Services.Plans.DeclaredPlannableOperations());

        AgentOperationFacts.KindOf(message).ShouldBe(kind);
        AgentOperationFacts.HowOf(message, facts).ShouldBe(how);
    }

    [Fact]
    public void ACommandAPlanCannotHold_IsSentDirectly()
    {
        var facts = new AgentOperationFactsDto { Plannable = false, PlanRequired = AgentOperationFacts.PlanNever };

        AgentOperationFacts.HowOf(typeof(UpdateEnvironmentCommand), facts).ShouldBe(AgentOperationFacts.HowDirect);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("read", true)]
    [InlineData("change", true)]
    [InlineData("any", true)]
    [InlineData("READ", false)]
    [InlineData("write", false)]
    public void TheSearchKind_IsOneTheSearchKnows(string kind, bool valid)
    {
        new SearchOperationsRequestValidator().Validate(new SearchOperationsRequest { Kind = kind }).IsValid.ShouldBe(valid);
    }
}
