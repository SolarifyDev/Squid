using System.Linq;
using Mediator.Net.Contracts;
using Microsoft.OpenApi.Any;
using Squid.Api.OpenApi;
using Squid.Api.Routing;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Messaging;
using Squid.Core.Services.Plans;
using Squid.Message.Attributes;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Machine;
using Squid.Message.Commands.Plans;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;
using Squid.Message.Requests.Plans;

namespace Squid.UnitTests.OpenApi;

/// <summary>
/// <c>x-squid-agent</c> says what an AI agent needs for each message, every field what the gate's own decision table answers, and an operation
/// an agent can be answered 428 for documents it (a human-only one never is).
/// </summary>
public class AiAgentFilterTests
{
    // Stands in for the route table: a command only a legacy route sends (the install scripts) cannot be planned.
    private static readonly IPlannableOperations Plannable = new FakePlannable();

    [Theory]
    [InlineData(typeof(CreatePlanRequest), false, false, "never", false, true)]
    [InlineData(typeof(ApplyPlanCommand), false, false, "never", false, false)]
    [InlineData(typeof(CreateEnvironmentCommand), false, true, "whenTouchingProtectedEnvironment", true, false)]
    [InlineData(typeof(UpdateEnvironmentCommand), false, true, "bySpacePolicy", true, false)]
    [InlineData(typeof(CreateDeploymentCommand), false, true, "always", false, false)]   // always planned: the key never decides it
    [InlineData(typeof(UpdateEnvironmentProtectionCommand), true, false, "never", false, false)]
    [InlineData(typeof(PushBuiltInPackageCommand), false, false, "bySpacePolicy", true, false)]
    [InlineData(typeof(GenerateTentacleInstallScriptCommand), false, false, "notAvailable", false, false)]
    public void Extension_DescribesWhatAnAiAgentNeeds(Type message, bool humanOnly, bool plannable, string planRequired, bool keyRequired, bool allowedWhenReadOnly)
    {
        var described = AiAgentFilter.Describe(message, Plannable);

        ((OpenApiBoolean)described["humanOnly"]).Value.ShouldBe(humanOnly);
        ((OpenApiBoolean)described["plannable"]).Value.ShouldBe(plannable);
        ((OpenApiString)described["planRequired"]).Value.ShouldBe(planRequired);
        ((OpenApiBoolean)described["idempotencyKeyRequired"]).Value.ShouldBe(keyRequired);
        ((OpenApiBoolean)described["allowedWhenReadOnly"]).Value.ShouldBe(allowedWhenReadOnly);
    }

    // Every message's extension against the gate's table, asked directly: a direct call with no key, in each Medium mode, in a ReadOnly space.
    [Theory]
    [MemberData(nameof(EveryMessage))]
    public void Extension_IsWhatTheGatesDecisionTableAnswers_ForEveryMessage(Type message)
    {
        var described = AiAgentFilter.Describe(message, Plannable);
        var humanOnly = MessageMetadata.IsHumanOnly(message);
        var facts = new AgentCallFacts(AgentRiskPolicy.KindWhenSent(message), AgentAccess.Enabled, MediumRiskMode.Plan, AgentRiskPolicy.EffectiveRisk(MessageMetadata.RiskOf(message), false), Plannable.WhyNotPlannable(message) == null, false);
        var keyRefused = Enum.GetValues<MediumRiskMode>().Any(mode => AgentRiskPolicy.Decide(facts with { MediumRiskMode = mode }) == AgentGateVerdict.IdempotencyKeyRequired);
        var directlyAlways = AgentRiskPolicy.Decide(facts with { MediumRiskMode = MediumRiskMode.Direct, HasIdempotencyKey = true });

        ((OpenApiBoolean)described["humanOnly"]).Value.ShouldBe(humanOnly);
        ((OpenApiBoolean)described["idempotencyKeyRequired"]).Value.ShouldBe(!humanOnly && keyRefused);
        ((OpenApiBoolean)described["allowedWhenReadOnly"]).Value.ShouldBe(!humanOnly && AgentRiskPolicy.Decide(facts with { Access = AgentAccess.ReadOnly, HasIdempotencyKey = true }) == AgentGateVerdict.Allowed);

        if (!humanOnly && directlyAlways == AgentGateVerdict.PlanRequired) ((OpenApiString)described["planRequired"]).Value.ShouldBe(AiAgentFilter.PlanAlways);
        if (!humanOnly && directlyAlways == AgentGateVerdict.NotAvailable) ((OpenApiString)described["planRequired"]).Value.ShouldBe(AiAgentFilter.PlanNotAvailable);
    }

    [Theory]
    [InlineData(typeof(CreateEnvironmentCommand), true, true)]
    [InlineData(typeof(CreateEnvironmentCommand), false, false)]               // a legacy route answers 200 with the code in the envelope
    [InlineData(typeof(CreatePlanRequest), true, false)]                       // a read is never a precondition failure
    [InlineData(typeof(ApplyPlanCommand), true, false)]                        // the apply needs neither a plan nor a key of its own
    [InlineData(typeof(UpdateEnvironmentProtectionCommand), true, false)]      // human-only: an agent is refused 403, never told to plan
    public void PreconditionRequired_IsDocumented_OnlyWhereAnAgentCanBeAnswered428(Type message, bool canonical, bool documented)
    {
        var description = canonical ? FakeApiDescriptions.Of("POST", "api/v2/widgets", message, metadata: new CanonicalRouteMetadata("Widgets_Create")) : FakeApiDescriptions.Of("POST", "api/widgets/create", message);
        var operation = FakeApiDescriptions.Operation();

        new AiAgentFilter(FakeApiDescriptions.Messages(), Plannable).Apply(operation, FakeApiDescriptions.Context(description));

        operation.Extensions.ShouldContainKey(AiAgentFilter.Extension);
        operation.Responses.ContainsKey("428").ShouldBe(documented);

        if (documented) operation.Responses["428"].Content["application/json"].Schema.Reference.Id.ShouldBe("SquidResponse");
    }

    [Fact]
    public void Extension_IsAbsent_WhenTheActionBindsNoMessage()
    {
        var operation = FakeApiDescriptions.Operation();

        new AiAgentFilter(FakeApiDescriptions.Messages(), Plannable).Apply(operation, FakeApiDescriptions.Context(FakeApiDescriptions.Of("POST", "api/widgets")));

        operation.Extensions.ShouldNotContainKey(AiAgentFilter.Extension);
    }

    public static IEnumerable<object[]> EveryMessage() => typeof(MessageSummaryAttribute).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && (typeof(ICommand).IsAssignableFrom(t) || typeof(IRequest).IsAssignableFrom(t))).Select(t => new object[] { t });

    private sealed class FakePlannable : IPlannableOperations
    {
        private static readonly Type[] LegacyOnly = [typeof(GenerateTentacleInstallScriptCommand), typeof(GenerateKubernetesAgentInstallScriptCommand)];

        public string WhyNotPlannable(Type messageType) => PlannableMessages.DeclaredReason(messageType) ?? (LegacyOnly.Contains(messageType) ? "legacy route only" : null);
    }
}
