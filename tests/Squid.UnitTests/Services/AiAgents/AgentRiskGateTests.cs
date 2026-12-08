using System.Linq;
using Mediator.Net.Contracts;
using Npgsql;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Plans;
using Squid.Message.Attributes;
using Squid.Message.Commands.Plans;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.AiAgents;

/// <summary>
/// The gate over the decision table: who is gated at all (and what a call that is not an AI agent's builds: nothing), which spaces a message
/// counts in (the one it names and every one its resources are really in, the strictest policy winning), how a message's kind is told apart
/// (only the plan driver's own marker makes an operation part of a plan, never a key the client chose), when protection is looked up and in
/// which spaces, and what a failed lookup means.
/// </summary>
public class AgentRiskGateTests
{
    private readonly Mock<ICallerOriginAccessor> _origin = new();
    private readonly HttpAgentCallContext _callContext = new();
    private readonly DryRunScope _dryRun = new();
    private readonly Mock<ISpaceAgentPolicyService> _policies = new();
    private readonly Mock<IMessageScopeTargetResolver> _targets = new();
    private readonly Mock<IResourceScopeResolverRegistry> _resolvers = new();
    private readonly Mock<IPlannableOperations> _plannable = new();
    private readonly Mock<IProtectedEnvironmentReasons> _protected = new();
    private readonly List<string> _built = [];
    private readonly AgentRiskGate _gate;

    public AgentRiskGateTests()
    {
        var services = new AgentRiskGateServices(Built("policies", _policies), Built("targets", _targets), Built("resolvers", _resolvers), Built("plannable", _plannable), Built("protection", _protected));

        _gate = new AgentRiskGate(_origin.Object, _callContext, _dryRun, services);
        WithPolicy(AgentAccess.Enabled, MediumRiskMode.Plan);
        WithResourceSpaces(1);
        WithProtection(false);
        _plannable.Setup(p => p.WhyNotPlannable(It.IsAny<Type>())).Returns((Type t) => t == typeof(UnplannableMediumCommand) ? "a stream" : null);
    }

    [Theory]
    [InlineData(typeof(HighCommand))]
    [InlineData(typeof(LowCommand))]
    [InlineData(typeof(NamedResourceCommand))]
    [InlineData(typeof(PlainRequest))]
    public async Task ACallerOtherThanAnAiAgent_IsNeverGated_AndBuildsNothing(Type messageType)
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(false);
        WithPolicy(AgentAccess.Disabled, MediumRiskMode.Plan);

        await _gate.EnsureAllowedAsync(Activator.CreateInstance(messageType)!, CancellationToken.None);

        _built.ShouldBeEmpty("a call that is not an AI agent's must not build the policy service, the resolver, the plan catalog or the protection lookup");
    }

    public enum Sent
    {
        Directly,
        DirectlyWithKey,
        DirectlyWithAPlanShapedKey,
        AsPlanOperation,
        InADryRun
    }

    [Theory]
    [InlineData(typeof(LowCommand), Sent.Directly, false, typeof(IdempotencyKeyRequiredException))]
    [InlineData(typeof(LowCommand), Sent.DirectlyWithKey, false, null)]
    [InlineData(typeof(LowCommand), Sent.DirectlyWithKey, true, typeof(PlanRequiredException))]
    [InlineData(typeof(LowCommand), Sent.AsPlanOperation, true, null)]
    [InlineData(typeof(LowCommand), Sent.InADryRun, true, null)]
    [InlineData(typeof(MediumCommand), Sent.DirectlyWithKey, false, typeof(PlanRequiredException))]
    [InlineData(typeof(MediumCommand), Sent.DirectlyWithAPlanShapedKey, false, typeof(PlanRequiredException))]
    [InlineData(typeof(MediumCommand), Sent.AsPlanOperation, false, null)]
    [InlineData(typeof(MediumCommand), Sent.InADryRun, false, null)]
    [InlineData(typeof(HighCommand), Sent.DirectlyWithKey, false, typeof(PlanRequiredException))]
    [InlineData(typeof(HighCommand), Sent.AsPlanOperation, true, null)]
    [InlineData(typeof(UndeclaredCommand), Sent.DirectlyWithKey, false, typeof(PlanRequiredException))]
    [InlineData(typeof(UnplannableMediumCommand), Sent.DirectlyWithKey, false, typeof(NotAvailableToAiAgentsException))]
    [InlineData(typeof(ApplyPlanCommand), Sent.Directly, false, null)]
    [InlineData(typeof(PlainRequest), Sent.Directly, true, null)]
    public async Task AnAiAgentsMessage_IsDecidedByHowItWasSent_ItsRisk_AndProtection(Type messageType, Sent sent, bool touchesProtected, Type refusal)
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        WithProtection(touchesProtected);
        var message = (IMessage)Activator.CreateInstance(messageType)!;
        Send(message, sent);

        var thrown = await Record.ExceptionAsync(() => _gate.EnsureAllowedAsync(message, CancellationToken.None));

        (thrown?.GetType()).ShouldBe(refusal);
    }

    [Theory]
    [InlineData(AgentAccess.Disabled, typeof(PlainRequest), typeof(AiAgentAccessDisabledException))]
    [InlineData(AgentAccess.Disabled, typeof(ApplyPlanCommand), typeof(AiAgentAccessDisabledException))]
    [InlineData(AgentAccess.ReadOnly, typeof(PlainRequest), null)]
    [InlineData(AgentAccess.ReadOnly, typeof(LowCommand), typeof(AiAgentWritesDisabledException))]
    [InlineData(AgentAccess.ReadOnly, typeof(ApplyPlanCommand), typeof(AiAgentWritesDisabledException))]
    public async Task TheSpacesAccess_ComesBeforeRisk(AgentAccess access, Type messageType, Type refusal)
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        WithPolicy(access, MediumRiskMode.Plan);
        var message = (IMessage)Activator.CreateInstance(messageType)!;
        Send(message, Sent.DirectlyWithKey);

        var thrown = await Record.ExceptionAsync(() => _gate.EnsureAllowedAsync(message, CancellationToken.None));

        (thrown?.GetType()).ShouldBe(refusal);
    }

    // The named space is the caller's to choose; where the resources really are is not. Both count, the strictest policy among them winning.
    [Theory]
    [InlineData(0, new[] { 5 }, new[] { 5 })]          // no space named: the resource's own space
    [InlineData(1, new[] { 5 }, new[] { 1, 5 })]       // another space named: both
    [InlineData(5, new[] { 5 }, new[] { 5 })]
    [InlineData(1, new int[0], new[] { 1 })]           // nothing found (the handler answers not found): the named space
    public async Task TheSpacesCounted_AreTheNamedOneAndEveryOneTheResourcesAreIn(int named, int[] resourceSpaces, int[] expected)
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        WithResourceSpaces(resourceSpaces);
        var message = new NamedResourceCommand { SpaceId = named, Id = 42 };
        Send(message, Sent.DirectlyWithKey);

        await _gate.EnsureAllowedAsync(message, CancellationToken.None);

        _policies.Verify(p => p.GetStrictestAsync(It.Is<IReadOnlyCollection<int>>(s => s.OrderBy(i => i).SequenceEqual(expected)), It.IsAny<CancellationToken>()), Times.Once);
        _protected.Verify(p => p.OfMessageAsync(It.Is<IReadOnlyCollection<int>>(s => s.OrderBy(i => i).SequenceEqual(expected)), message, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AMessageNamingResourcesOfNoResolvableSpace_AndNoSpace_IsRefused()
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        WithResourceSpaces();
        var message = new NamedResourceCommand { Id = 42 };
        Send(message, Sent.DirectlyWithKey);

        await Should.ThrowAsync<AiAgentSpaceUnresolvedException>(() => _gate.EnsureAllowedAsync(message, CancellationToken.None));

        _policies.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AMessageOfSystemResourcesOnly_OrOfNoResourceAtAll_UsesTheServerDefaults()
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        _targets.Setup(t => t.ResolveSpacesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceSpaces([], true));

        var system = new NamedResourceCommand { Id = 42 };
        Send(system, Sent.DirectlyWithKey);

        await _gate.EnsureAllowedAsync(system, CancellationToken.None);
        await _gate.EnsureAllowedAsync(new PlainRequest(), CancellationToken.None);

        _policies.Verify(p => p.GetStrictestAsync(It.Is<IReadOnlyCollection<int>>(s => s.Count == 0), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // The space-resolution rule: a message that acts in a space (it names one, names resources, or locates one) must land in a concrete space;
    // 0 or none is never the default space or every space. A server-level message (no space concept) keeps the server defaults.
    [Theory]
    [InlineData(typeof(SpaceListRequest), typeof(AiAgentSpaceUnresolvedException))]     // names a space it left empty: would list every space
    [InlineData(typeof(LowCommand), typeof(AiAgentSpaceUnresolvedException))]
    [InlineData(typeof(SpaceIdCommand), typeof(AiAgentSpaceUnresolvedException))]        // locates a space by a property left at 0
    [InlineData(typeof(PlainRequest), null)]                                             // server-level
    public async Task AMessageThatActsInASpace_MustLandInOne(Type messageType, Type refusal)
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        WithResourceSpaces();
        var message = Activator.CreateInstance(messageType)!;
        Send(message, Sent.DirectlyWithKey);

        var thrown = await Record.ExceptionAsync(() => _gate.EnsureAllowedAsync(message, CancellationToken.None));

        (thrown?.GetType()).ShouldBe(refusal);
    }

    [Fact]
    public async Task ASpaceLocatedByAProperty_IsTheSpaceThePolicyComesFrom()
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        WithResourceSpaces();
        var message = new SpaceIdCommand { TargetSpaceId = 9 };
        Send(message, Sent.DirectlyWithKey);

        await _gate.EnsureAllowedAsync(message, CancellationToken.None);

        _policies.Verify(p => p.GetStrictestAsync(It.Is<IReadOnlyCollection<int>>(s => s.SequenceEqual(new[] { 9 })), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(4, false, new[] { 4 }, null)]                                            // the team's space
    [InlineData(null, true, new int[0], null)]                                           // a system team: server defaults
    [InlineData(null, false, new int[0], typeof(AiAgentSpaceUnresolvedException))]       // no space and not a system resource
    public async Task AResourceLocatingTheSpace_IsLocatedByItsResolver(int? teamSpace, bool systemWhenSpaceless, int[] expected, Type refusal)
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        WithResourceSpaces();
        var resolver = new Mock<IResourceScopeResolver>();
        resolver.SetupGet(r => r.IsSystemWhenSpaceless).Returns(systemWhenSpaceless);
        resolver.Setup(r => r.LocateAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([new LocatedResource(ResourceKind.Team, 3, teamSpace, [])]);
        _resolvers.Setup(r => r.Get(ResourceKind.Team)).Returns(resolver.Object);
        var message = new TeamRequest { TeamId = 3 };

        var thrown = await Record.ExceptionAsync(() => _gate.EnsureAllowedAsync(message, CancellationToken.None));

        (thrown?.GetType()).ShouldBe(refusal);

        if (refusal == null) _policies.Verify(p => p.GetStrictestAsync(It.Is<IReadOnlyCollection<int>>(s => s.SequenceEqual(expected)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MediumDirectMode_LetsAMediumChangeThroughWithAKey_UnlessItTouchesAProtectedEnvironment()
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        WithPolicy(AgentAccess.Enabled, MediumRiskMode.Direct);
        var message = new MediumCommand { SpaceId = 7 };
        Send(message, Sent.DirectlyWithKey);

        await _gate.EnsureAllowedAsync(message, CancellationToken.None);

        WithProtection(true);
        var refused = await Should.ThrowAsync<PlanRequiredException>(() => _gate.EnsureAllowedAsync(message, CancellationToken.None));
        refused.Risk.ShouldBe(ChangeRisk.High);
    }

    [Fact]
    public async Task AChangeThatNeedsAPlanAnyway_DoesNotLookProtectionUp()
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        var message = new HighCommand();
        Send(message, Sent.DirectlyWithKey);

        await Should.ThrowAsync<PlanRequiredException>(() => _gate.EnsureAllowedAsync(message, CancellationToken.None));

        _built.ShouldNotContain("protection");
    }

    [Fact]
    public async Task AProtectionLookupTheDatabaseFailed_CountsAsTouchingOne()
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        _protected.Setup(p => p.OfMessageAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<object>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("transient", new NpgsqlException("down")));
        var message = new LowCommand();
        Send(message, Sent.DirectlyWithKey);

        await Should.ThrowAsync<PlanRequiredException>(() => _gate.EnsureAllowedAsync(message, CancellationToken.None));
    }

    [Fact]
    public async Task ADomainFailureOfTheLookup_ReachesTheCallerAsItIs()
    {
        _origin.SetupGet(o => o.IsAiAgent).Returns(true);
        _protected.Setup(p => p.OfMessageAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<object>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ArgumentException("no such release"));
        var message = new LowCommand();
        Send(message, Sent.DirectlyWithKey);

        await Should.ThrowAsync<ArgumentException>(() => _gate.EnsureAllowedAsync(message, CancellationToken.None));
    }

    private Lazy<T> Built<T>(string name, Mock<T> mock) where T : class => new(() =>
    {
        _built.Add(name);

        return mock.Object;
    });

    private void Send(object message, Sent sent)
    {
        switch (sent)
        {
            case Sent.DirectlyWithKey: _callContext.Submit(message, new AgentCallCredentials("k-1")); break;
            case Sent.DirectlyWithAPlanShapedKey: _callContext.Submit(message, new AgentCallCredentials(PlanService.OperationIdempotencyKey("abc", 0))); break;
            case Sent.AsPlanOperation: _callContext.Submit(message, new AgentCallCredentials(PlanService.OperationIdempotencyKey("abc", 0), "abc")); break;
            case Sent.InADryRun: _dryRun.Mark(message); _callContext.Submit(message); break;
        }
    }

    private void WithPolicy(AgentAccess access, MediumRiskMode mode) => _policies.Setup(p => p.GetStrictestAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SpaceAgentPolicyDto { AgentAccess = access, MediumRiskMode = mode });

    private void WithResourceSpaces(params int[] spaces) => _targets.Setup(t => t.ResolveSpacesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceSpaces(spaces, false));

    private void WithProtection(bool touches)
    {
        List<PlanRiskReasonDto> reasons = touches ? [new PlanRiskReasonDto { Code = PlanRiskReasonDto.ProtectedEnvironment, EnvironmentId = 1 }] : [];

        _protected.Setup(p => p.OfMessageAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync(reasons);
    }

    [ChangeRisk(ChangeRisk.Low)]
    public sealed class LowCommand : ICommand, ISpaceScoped
    {
        public int? SpaceId { get; set; }
    }

    [ChangeRisk(ChangeRisk.Medium)]
    public sealed class MediumCommand : ICommand, ISpaceScoped
    {
        public int? SpaceId { get; set; }
    }

    [ChangeRisk(ChangeRisk.High)]
    public sealed class HighCommand : ICommand, ISpaceScoped
    {
        public int? SpaceId { get; set; }
    }

    [ChangeRisk(ChangeRisk.Low)]
    public sealed class NamedResourceCommand : ICommand, ISpaceScoped
    {
        public int? SpaceId { get; set; }

        [ResourceScope(ResourceKind.Environment)]
        public int Id { get; set; }
    }

    public sealed class UndeclaredCommand : ICommand
    {
    }

    public sealed class SpaceListRequest : IRequest, ISpaceScoped
    {
        public int? SpaceId { get; set; }
    }

    [ChangeRisk(ChangeRisk.Low)]
    public sealed class SpaceIdCommand : ICommand
    {
        [LocatesSpace]
        public int TargetSpaceId { get; set; }
    }

    public sealed class TeamRequest : IRequest
    {
        [LocatesSpace(ResourceKind.Team)]
        public int TeamId { get; set; }
    }

    [ChangeRisk(ChangeRisk.Medium)]
    public sealed class UnplannableMediumCommand : ICommand
    {
    }

    public sealed class PlainRequest : IRequest
    {
    }
}
