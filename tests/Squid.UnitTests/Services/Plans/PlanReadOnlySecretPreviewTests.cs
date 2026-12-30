using System.Linq;
using System.Text.Json;
using Mediator.Net;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Api.Errors;
using Squid.Core.Middlewares.DryRun;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Errors;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.Authentication;
using Squid.Core.Settings.Plans;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Events;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Plans;
using Squid.Message.Models.Secrets;
using Squid.Message.Requests.Plans;

namespace Squid.UnitTests.Services.Plans;

/// <summary>
/// A preview asks for a secret slot only where the plan could be applied: an AI agent previewing in a ReadOnly space opens no slot (a slot is a
/// database row and a link that invites a person to type a real secret), and its blocker says why. Everyone else is asked exactly as before.
/// </summary>
public class PlanReadOnlySecretPreviewTests
{
    private readonly Mock<IPlanSecretResolver> _secrets = new();
    private readonly Mock<IAgentRiskGate> _gate = new();
    private readonly Mock<IMediator> _mediator = new();
    private readonly Mock<ICallerOriginAccessor> _origin = new();
    private readonly DryRunScope _dryRun = new();

    public PlanReadOnlySecretPreviewTests()
    {
        _secrets.Setup(s => s.AskAsync(It.IsAny<SecretSlotAsk>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SecretSlotDto { Id = "slot-1", Label = "Password", State = Squid.Message.Enums.Secrets.SecretSlotState.Pending, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
        _secrets.Setup(s => s.FillUrl(It.IsAny<string>())).Returns("https://squid.test/fill");
        _mediator.Setup(m => m.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(It.IsAny<UpdateVariableSetCommand>(), It.IsAny<CancellationToken>())).Returns<UpdateVariableSetCommand, CancellationToken>((command, _) => throw new DryRunHaltException(command.GetType()));
    }

    [Theory]
    [InlineData(true, AgentAccess.Enabled, 1, false)]   // agent, Enabled: asked as before
    [InlineData(true, AgentAccess.ReadOnly, 0, true)]   // agent, ReadOnly: no slot, a blocker says why
    [InlineData(true, AgentAccess.Disabled, 0, true)]   // agent, Disabled: no slot either
    [InlineData(false, AgentAccess.ReadOnly, 1, false)] // a person: the policy is none of their business
    public async Task ANewSecret_IsAskedFor_UnlessAnAiAgentPreviewsInASpaceThatIsNotEnabled(bool aiAgent, AgentAccess access, int asked, bool refusedHere)
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(aiAgent);
        _gate.Setup(g => g.AccessOfAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync(access);

        var preview = (await Service().PreviewAsync(Request("new"), CancellationToken.None)).Operations.Single();

        _secrets.Verify(s => s.AskAsync(It.IsAny<SecretSlotAsk>(), It.IsAny<CancellationToken>()), Times.Exactly(asked));
        preview.Blockers.Where(b => b.Code == PlanIssueCodes.AiAgentWritesDisabled).Select(b => b.Field).ShouldBe(refusedHere ? new[] { "/body/variables/0/value" } : Array.Empty<string>());
        preview.Blockers.Any(b => b.Code == PlanIssueCodes.SecretNeeded).ShouldBe(!refusedHere);
        preview.Outcome.ShouldBe(PlanOperationOutcome.Blocked);
    }

    [Fact]
    public async Task AnExistingSlot_IsStillLookedUpReadOnly_InAReadOnlySpace()
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        _gate.Setup(g => g.AccessOfAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync(AgentAccess.ReadOnly);

        await Service().PreviewAsync(Request("slot-1"), CancellationToken.None);

        _secrets.Verify(s => s.FindAsync("slot-1", 1, It.IsAny<SecretSlotTarget>(), It.IsAny<CancellationToken>()), Times.Once);
        _secrets.Verify(s => s.AskAsync(It.IsAny<SecretSlotAsk>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AMessageInNoSpace_AsksForNothing_AndTheDryRunReportsIt()
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        _gate.Setup(g => g.AccessOfAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ThrowsAsync(new AiAgentSpaceUnresolvedException("UpdateVariableSetCommand"));

        await Service().PreviewAsync(Request("new"), CancellationToken.None);

        _secrets.Verify(s => s.AskAsync(It.IsAny<SecretSlotAsk>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APlanWithoutANewSecret_NeverReadsThePolicy()
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);

        await Service().PreviewAsync(Request("generate"), CancellationToken.None);

        _gate.Verify(g => g.AccessOfAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AFaultInTheChecks_IsToldInSquidsWords()
    {
        _mediator.Setup(m => m.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(It.IsAny<UpdateVariableSetCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(new PostgresException("relation \"secret_table\" does not exist", "ERROR", "ERROR", "42P01"));

        var preview = (await Service(new SquidFaultReader()).PreviewAsync(Request("generate"), CancellationToken.None)).Operations.Single();

        preview.Blockers.Single(b => b.Code == PlanIssueCodes.Rejected).Message.ShouldBe("Squid ran into an unexpected error. Its log says more.");
    }

    private static CreatePlanRequest Request(string source) => new() { SpaceId = 1, Operations = [new PlanOperationDto { Ref = "vars", OperationId = "VariableSet_UpdateVariableSet", Body = JsonDocument.Parse($$"""{"id":5,"variables":[{"name":"DbPassword","value":{"$secret":"{{source}}","label":"Password"},"isSensitive":true}]}""").RootElement.Clone() }] };

    private PlanService Service(IFaultReader faults = null)
    {
        var user = new Mock<ICurrentUser>();
        var provenance = new Mock<IRequestProvenanceAccessor>();
        var stamps = new Mock<IResourceStateStamps>();
        var key = new JwtSymmetricKeySetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "plan-readonly-secret-tests" }).Build());

        user.Setup(u => u.Id).Returns(7);
        provenance.Setup(p => p.Current).Returns(new RequestProvenance(Squid.Message.Enums.Events.EventIdentityEstablishedWith.SessionCookie, null, null));
        stamps.Setup(s => s.StampAsync(It.IsAny<ResourceKind>(), It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<int, string>());

        return new PlanService(new Binder(), _mediator.Object, _dryRun, new HttpAgentCallContext(), Registry(), Authorization(), user.Object, provenance.Object, _origin.Object, stamps.Object, new PlanRequestHash(key), new PlanTokenCodec(key), new PlanSetting(), [], Protected(), Mock.Of<IAppliedPlans>(), Mock.Of<IRepository>(), Mock.Of<IUnitOfWork>(), Mock.Of<IEventService>(), _secrets.Object, _gate.Object, Mock.Of<Squid.Core.Services.Plans.Approvals.IPlanApprovals>(), Mock.Of<Squid.Core.Services.Plans.Approvals.IPlanApprovalRequesters>(), Mock.Of<Squid.Core.Services.Plans.Approvals.IPersonBehindCall>(), Mock.Of<Squid.Core.Services.AiAgents.IAssistantRunAccessor>(), new Squid.Core.Services.Assistant.Writes.AssistantWritePolicy(), faults ?? Mock.Of<IFaultReader>());
    }

    private static IProtectedEnvironmentReasons Protected()
    {
        var reasons = new Mock<IProtectedEnvironmentReasons>();

        reasons.Setup(p => p.OfOperationAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<object>(), It.IsAny<IReadOnlyCollection<PlanTargetDto>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        return reasons.Object;
    }

    private static IAuthorizationService Authorization()
    {
        var authorization = new Mock<IAuthorizationService>();

        authorization.Setup(a => a.CheckPermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(PermissionCheckResult.Authorized());

        return authorization.Object;
    }

    private static IResourceScopeResolverRegistry Registry()
    {
        var resolver = new Mock<IResourceScopeResolver>();
        var registry = new Mock<IResourceScopeResolverRegistry>();

        resolver.Setup(r => r.LocateAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        registry.Setup(r => r.Get(It.IsAny<ResourceKind>())).Returns(resolver.Object);

        return registry.Object;
    }

    private sealed class Binder : IOperationBinder
    {
        public BoundOperation Bind(PlanOperationDto operation)
        {
            var command = operation.Body!.Value.Deserialize<UpdateVariableSetCommand>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

            command.SpaceId = 1;

            return new BoundOperation(command, "PUT", typeof(UpdateVariableSetResponse), [], []);
        }
    }
}
