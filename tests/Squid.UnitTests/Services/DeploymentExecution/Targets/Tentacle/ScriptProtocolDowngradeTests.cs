using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Halibut;
using Halibut.Exceptions;
using Squid.Core.Halibut.Resilience;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Tentacle.Dispatchers;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Settings.Halibut;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.UnitTests.Services.DeploymentExecution.Targets.Tentacle;

/// <summary>
/// An agent that was downgraded (UpgradeMachineCommand supports downgrades) stops serving ScriptService V2, but
/// answers a V2 call with a plain transport exception the classifier treats as a blip — so before the fix a V2 ticket
/// paused on every resume forever, each pause charging the machine breaker. These pin the decisions the strategy now
/// takes, each against a refresher whose agent answer is scripted: V2 withdrawn (answered, no V2) vs still advertised
/// vs unanswered, for a fresh dispatch and for a resume.
/// </summary>
[Collection("HalibutPollingWorkAdmissionStaticState")]
public class ScriptProtocolDowngradeTests
{
    private const int MachineId = 42;
    private static readonly DispatchSlot Slot = new(MachineId, 11, 22);

    private readonly List<string> _events = new();
    private readonly FakeV1Agent _v1;
    private readonly FakeV2Agent _v2;
    private readonly FakeClientFactories _factories;
    private readonly VersionedFakeStore _store;
    private readonly FakeCapabilitiesRefresher _refresher;
    private readonly InMemoryMachineRuntimeCapabilitiesCache _cache = new();
    private readonly MachineCircuitBreakerRegistry _breakers = new(new HalibutSetting());
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Machine _machine = new() { Id = MachineId, Name = "agent-42", Endpoint = """{"CommunicationStyle":"KubernetesAgent","SubscriptionId":"sub-dg","Thumbprint":"AABBCCDD"}""" };

    public ScriptProtocolDowngradeTests()
    {
        _v1 = new FakeV1Agent(_events);
        _v2 = new FakeV2Agent(_events);
        _factories = new FakeClientFactories(_v1, _v2);
        _store = new VersionedFakeStore(_events);
        _refresher = new FakeCapabilitiesRefresher(_events);

        // This pod's cache is stale: it still advertises V2 although the agent was downgraded.
        _cache.Store(MachineId, new Dictionary<string, string> { ["os"] = "Linux" }, "2.0.0", new[] { "IScriptService/v1", ScriptServiceCapabilities.V2 });
    }

    private static MachineRuntimeCapabilities V1OnlyAgent() => new() { SupportedServices = new[] { "IScriptService/v1" } };

    private static MachineRuntimeCapabilities V2Agent() => new() { SupportedServices = new[] { "IScriptService/v1", ScriptServiceCapabilities.V2 } };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MacOSRunbook_IsRejectedBeforeRecordingOrStarting_WithoutBlockingDeployments(bool v2)
    {
        _refresher.AgentAnswer = new MachineRuntimeCapabilities
        {
            Os = AgentOperatingSystems.MacOS,
            SupportedServices = (v2 ? V2Agent() : V1OnlyAgent()).SupportedServices
        };
        var request = Request();
        request.RequireStrictStopProof = true;
        request.RetainTicketOnTimeout = true;

        var error = await Assert.ThrowsAnyAsync<DeploymentTargetException>(() =>
            Strategy().ExecuteScriptAsync(request, CancellationToken.None));

        error.Message.ShouldContain("cannot verify that all script descendants stopped");
        _breakers.GetOrCreate(MachineId).ConsecutiveFailures.ShouldBe(0);
        _events.ShouldNotContain(item => item.StartsWith("Store.Record"));
        _v1.StartCalls.ShouldBe(0);
        _v2.StartCalls.ShouldBe(0);

        request.RequireStrictStopProof = false;
        (await Strategy().ExecuteScriptAsync(request, CancellationToken.None)).Success.ShouldBeTrue();
        _v1.StartCalls.ShouldBe(v2 ? 0 : 1);
        _v2.StartCalls.ShouldBe(v2 ? 1 : 0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Dispatch_SetsRequireProcessTreeStopOnlyForRunbooks(bool v2, bool isRunbook)
    {
        if (!v2) _cache.Invalidate(MachineId);
        _refresher.AgentAnswer = v2 ? V2Agent() : V1OnlyAgent();
        var request = Request();
        request.RequireStrictStopProof = isRunbook;
        request.RetainTicketOnTimeout = isRunbook;

        (await Strategy().ExecuteScriptAsync(request, CancellationToken.None)).Success.ShouldBeTrue();

        if (v2)
            _v2.StartCommands.ShouldHaveSingleItem().RequireProcessTreeStop.ShouldBe(isRunbook);
        else
            _v1.StartCommands.ShouldHaveSingleItem().RequireProcessTreeStop.ShouldBe(isRunbook);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KubernetesAgentWithoutPatchPods_RejectsRunbookWithoutTrippingBreaker_WhileAllowingNormalDeployments(bool v2)
    {
        var epoch = Guid.NewGuid().ToString("N");
        var services = new List<string>
        {
            "IScriptService/v1",
            ScriptServiceCapabilities.FencedStart,
            ScriptServiceCapabilities.StopFenceEpochPrefix + epoch
        };
        if (v2) services.Add(ScriptServiceCapabilities.V2);

        _cache.Invalidate(MachineId);
        _refresher.AgentAnswer = new MachineRuntimeCapabilities
        {
            Os = AgentOperatingSystems.Linux,
            ScriptPodMode = "ScriptPod",
            CanPatchKubernetesPods = false,
            SupportedServices = services
        };

        var runbook = Request();
        runbook.RequireStrictStopProof = true;
        runbook.RetainTicketOnTimeout = true;

        var error = await Assert.ThrowsAnyAsync<DeploymentTargetException>(() =>
            Strategy().ExecuteScriptAsync(runbook, CancellationToken.None));

        error.Message.ShouldContain("patch pods");
        _breakers.GetOrCreate(MachineId).ConsecutiveFailures.ShouldBe(0);
        _events.ShouldNotContain(item => item.StartsWith("Store.Record"));
        _v1.StartCalls.ShouldBe(0);
        _v2.StartCalls.ShouldBe(0);

        var deploy = Request();
        deploy.RequiredDispatchLeaseOwner = "pod-1:run-deploy";
        deploy.RequireStrictStopProof = false;
        deploy.RetainTicketOnTimeout = false;
        if (v2) _cache.Store(MachineId, new Dictionary<string, string> { ["os"] = _refresher.AgentAnswer.Os ?? "Linux" }, "2.0.0", _refresher.AgentAnswer.SupportedServices.ToList());
        var store = new Moq.Mock<IInFlightScriptStore>();
        ScriptDispatchEndpoint recorded = null;
        store.Setup(s => s.RecordEndpointDispatchAsync(777, Slot, Moq.It.IsAny<string>(),
                v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1, Moq.It.IsAny<ScriptDispatchEndpoint>(), "pod-1:run-deploy", CancellationToken.None))
            .Callback<int, DispatchSlot, string, ScriptProtocolVersion, ScriptDispatchEndpoint, string, CancellationToken>((_, _, _, _, ep, _, _) => recorded = ep)
            .Returns(Task.CompletedTask);
        store.Setup(s => s.ClearIfCurrentAsync(777, Slot, Moq.It.IsAny<string>(), CancellationToken.None)).Returns(Task.CompletedTask);

        (await Strategy(store: store.Object).ExecuteScriptAsync(deploy, CancellationToken.None)).Success.ShouldBeTrue();
        recorded.ShouldNotBeNull();
        recorded.StopProofRequired.ShouldBe(false);
        recorded.StopFenceEpoch.ShouldBeNull();
        if (v2)
            _v2.StartCommands.ShouldHaveSingleItem().LegacyDispatchOnly.ShouldBeFalse();
        else
            _v1.StartCommands.ShouldHaveSingleItem().LegacyDispatchOnly.ShouldBeFalse();
    }

    // ── Fresh dispatch ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FreshDispatch_PersistsTheNegotiatedStopProofRequirement(bool v2, bool proofRequired)
    {
        var services = new List<string> { "IScriptService/v1" };
        if (v2) services.Add(ScriptServiceCapabilities.V2);
        // Agents released before fenced Start already advertise stop-proof epochs.
        if (proofRequired) services.Add(ScriptServiceCapabilities.StopFenceEpochPrefix + Guid.NewGuid().ToString("N"));
        _refresher.AgentAnswer = new MachineRuntimeCapabilities { SupportedServices = services };
        var store = new Moq.Mock<IInFlightScriptStore>();
        ScriptDispatchEndpoint recorded = null;
        store.Setup(s => s.RecordEndpointDispatchAsync(777, Slot, Moq.It.IsAny<string>(),
                v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1, Moq.It.IsAny<ScriptDispatchEndpoint>(), null, Moq.It.IsAny<CancellationToken>()))
            .Callback<int, DispatchSlot, string, ScriptProtocolVersion, ScriptDispatchEndpoint, string, CancellationToken>(
                (_, _, _, _, endpoint, _, _) => recorded = endpoint)
            .Returns(Task.CompletedTask);
        var request = Request();
        request.RetainTicketOnTimeout = true;

        (await Strategy(store: store.Object).ExecuteScriptAsync(request, CancellationToken.None)).Success.ShouldBeTrue();

        recorded.ShouldNotBeNull();
        recorded.StopProofRequired.ShouldBe(proofRequired);
    }

    [Fact]
    public async Task ProofRequired_ColdCapabilitiesTimeout_RecordsNoTicketAndDoesNotDispatch()
    {
        _cache.Invalidate(MachineId);
        var request = Request();
        request.RetainTicketOnTimeout = true;

        await Should.ThrowAsync<HalibutClientException>(() => Strategy().ExecuteScriptAsync(request, CancellationToken.None));

        _events.ShouldNotContain(item => item.StartsWith("Store.Record"));
        _v1.StartCalls.ShouldBe(0);
        _v2.StartCalls.ShouldBe(0);

        _refresher.AgentAnswer = V1OnlyAgent();
        (await Strategy().ExecuteScriptAsync(request, CancellationToken.None)).Success.ShouldBeTrue();
        _v1.StartCalls.ShouldBe(1);
    }

    [Fact]
    public async Task FencedV2Start_EndpointChangesAfterNegotiation_DoesNotRetryThroughLegacyV1()
    {
        var epoch = Guid.NewGuid().ToString("N");
        _refresher.AgentAnswer = new MachineRuntimeCapabilities
        {
            SupportedServices = [ScriptServiceCapabilities.V2, ScriptServiceCapabilities.FencedStart,
                ScriptServiceCapabilities.StopFenceEpochPrefix + epoch]
        };
        var replacement = new Moq.Mock<IAsyncScriptServiceV2>();
        replacement.Setup(client => client.StartScriptWithFenceAsync(Moq.It.IsAny<StartScriptCommandV2>(), epoch))
            .ThrowsAsync(new HalibutClientException("read past the end of the stream"));
        var request = Request();
        request.RetainTicketOnTimeout = true;

        await Should.ThrowAsync<HalibutClientException>(() =>
            Strategy(new FakeClientFactories(_v1, replacement.Object)).ExecuteScriptAsync(request, CancellationToken.None));

        replacement.Verify(client => client.StartScriptWithFenceAsync(Moq.It.IsAny<StartScriptCommandV2>(), epoch), Moq.Times.AtLeastOnce);
        replacement.Verify(client => client.StartScriptAsync(Moq.It.IsAny<StartScriptCommandV2>()), Moq.Times.Never);
        _v1.StartCalls.ShouldBe(0);
        _refresher.RefreshCalls.ShouldBe(1);
        _store.Recorded(Slot).ShouldBe(ScriptProtocolVersion.V2);
    }

    [Fact]
    public async Task Resume_WithAReplacementAgentsCanceledStatus_PreservesTheRecordedTicket()
    {
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        var endpoint = HalibutMachineExecutionStrategy.ParseMachineEndpoint(_machine);
        var record = new InFlightScript(Slot, ticket.TaskId, ScriptProtocolVersion.V2)
        {
            Endpoint = new ScriptDispatchEndpoint(endpoint.BaseUri.AbsoluteUri, endpoint.RemoteThumbprint)
            {
                StopFenceEpoch = Guid.NewGuid().ToString("N")
            }
        };
        var store = new Moq.Mock<IInFlightScriptStore>();
        store.Setup(s => s.TryGetDispatchAsync(777, Slot, CancellationToken.None)).ReturnsAsync(record);
        var response = new ScriptStatusResponseV2(ticket, ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
        {
            StopConfirmed = true,
            StartFenceEpoch = Guid.NewGuid().ToString("N")
        };
        var replacement = new Moq.Mock<IAsyncScriptServiceV2>();
        replacement.Setup(client => client.GetStatusAsync(Moq.It.IsAny<ScriptStatusRequestV2>())).ReturnsAsync(response);
        replacement.Setup(client => client.CancelScriptAsync(Moq.It.IsAny<CancelScriptCommandV2>())).ReturnsAsync(response);
        var request = Request();
        request.RetainTicketOnTimeout = true;

        var result = await Strategy(new FakeClientFactories(_v1, replacement.Object), store: store.Object)
            .ExecuteScriptAsync(request, CancellationToken.None);

        result.RemoteStopConfirmed.ShouldBe(false);
        store.Verify(s => s.ClearIfCurrentAsync(777, Slot, ticket.TaskId, Moq.It.IsAny<CancellationToken>()), Moq.Times.Never);
        replacement.Verify(client => client.StartScriptAsync(Moq.It.IsAny<StartScriptCommandV2>()), Moq.Times.Never);
    }

    [Fact]
    public async Task FreshV2Start_Fails_AgentAnswersItNoLongerAdvertisesV2_DispatchesTheSameTicketOverV1_AndDoesNotChargeTheBreaker()
    {
        _refresher.AgentAnswer = V1OnlyAgent();
        FailEveryV2Start(new HalibutClientException("read past the end of the stream"));

        var result = await Strategy().ExecuteScriptAsync(Request(), CancellationToken.None);

        result.Success.ShouldBeTrue();
        var ticket = _v1.StartCommands.ShouldHaveSingleItem().ScriptTicket.TaskId;
        _events.Where(e => e.StartsWith("Store.Record")).ShouldBe(new[] { $"Store.Record:42/11/22:{ticket}:V2", $"Store.Record:42/11/22:{ticket}:V1" }, "the pointer is re-recorded as V1 BEFORE the V1 start, so a crash in between resumes in the right dialect");
        _events.IndexOf($"Store.Record:42/11/22:{ticket}:V1").ShouldBeLessThan(_events.IndexOf($"V1.Start:{ticket}"));
        _v2.StartCommands.ShouldBeEmpty("a V1-only agent never ran the V2 start");
        _breakers.GetOrCreate(MachineId).ConsecutiveFailures.ShouldBe(0, "a protocol mismatch is not an agent outage");
        _events.ShouldContain("Store.Clear:42/11/22");
    }

    [Theory]
    [InlineData(typeof(ServiceNotFoundHalibutClientException))]
    [InlineData(typeof(MethodNotFoundHalibutClientException))]
    public async Task FreshV2Start_AgentLacksTheServiceOutright_AndWithdrewV2_FallsBackToV1(Type failure)
    {
        _refresher.AgentAnswer = V1OnlyAgent();
        FailEveryV2Start((Exception)Activator.CreateInstance(failure, "no such service"));

        var result = await Strategy().ExecuteScriptAsync(Request(), CancellationToken.None);

        result.Success.ShouldBeTrue();
        _v1.StartCalls.ShouldBe(1);
    }

    [Fact]
    public async Task FreshV2Start_Fails_ButTheAgentStillAdvertisesV2_RethrowsAndChargesTheBreaker_NeverFallsBack()
    {
        _refresher.AgentAnswer = V2Agent();
        FailEveryV2Start(new HalibutClientException("connection reset"));

        await Should.ThrowAsync<HalibutClientException>(() => Strategy().ExecuteScriptAsync(Request(), CancellationToken.None));

        _v1.StartCalls.ShouldBe(0, "V2 is still advertised, so this is a genuine transient failure: the deployment pauses and resumes over V2");
        _events.ShouldNotContain(e => e.StartsWith("Store.Clear"));
        _breakers.GetOrCreate(MachineId).ConsecutiveFailures.ShouldBe(1);
    }

    [Fact]
    public async Task FreshV2Start_Fails_ButTheAgentDoesNotAnswerTheCapabilitiesCall_RethrowsAndChargesTheBreaker()
    {
        _refresher.AgentAnswer = null;
        FailEveryV2Start(new HalibutClientException("unreachable"));

        await Should.ThrowAsync<HalibutClientException>(() => Strategy().ExecuteScriptAsync(Request(), CancellationToken.None));

        _refresher.RefreshCalls.ShouldBe(1);
        _v1.StartCalls.ShouldBe(0, "an unanswered capabilities call proves nothing about the agent's protocol");
        _breakers.GetOrCreate(MachineId).ConsecutiveFailures.ShouldBe(1);
    }

    [Fact]
    public async Task FreshV2Start_FailsWithANonTransientError_IsNotAProtocolMismatch_NoRefresh()
    {
        _refresher.AgentAnswer = V1OnlyAgent();
        FailEveryV2Start(new InvalidOperationException("boom"));

        await Should.ThrowAsync<InvalidOperationException>(() => Strategy().ExecuteScriptAsync(Request(), CancellationToken.None));

        _refresher.RefreshCalls.ShouldBe(0);
        _v1.StartCalls.ShouldBe(0);
    }

    [Fact]
    public async Task V1Start_Fails_NeverRefreshesCapabilities()
    {
        _cache.Invalidate(MachineId);
        _refresher.AgentAnswer = V1OnlyAgent();
        _v1.StartFailures.Enqueue(new HalibutClientException("response lost"));

        await Should.ThrowAsync<HalibutClientException>(() => Strategy().ExecuteScriptAsync(Request(), CancellationToken.None));

        _refresher.RefreshCalls.ShouldBe(0, "only a failed V2 call can be a protocol mismatch");
        _breakers.GetOrCreate(MachineId).ConsecutiveFailures.ShouldBe(1);
    }

    [Fact]
    public async Task EveryDispatch_FirstAdoptsTheSharedCapabilitiesSnapshot_ForThisMachine()
    {
        _cache.Invalidate(MachineId);

        await Strategy().ExecuteScriptAsync(Request(), CancellationToken.None);

        _refresher.SyncedMachines.ShouldBe(new[] { MachineId });
        _events.First().ShouldBe("Caps.Sync:42", "the snapshot is adopted before the protocol version is chosen");
    }

    [Fact]
    public async Task NormalLeasedDeployment_DoesNotProbeCapabilitiesBeforeStart_AndStillFallsBackV2ToV1()
    {
        _refresher.AgentAnswer = V1OnlyAgent();
        FailEveryV2Start(new HalibutClientException("read past the end of the stream"));
        var store = new Moq.Mock<IInFlightScriptStore>();
        var recordedProtocols = new List<ScriptProtocolVersion>();
        var recordedEndpoints = new List<ScriptDispatchEndpoint>();
        store.Setup(s => s.RecordEndpointDispatchAsync(777, Slot, Moq.It.IsAny<string>(), Moq.It.IsAny<ScriptProtocolVersion>(), Moq.It.IsAny<ScriptDispatchEndpoint>(), "pod-1:run-1", CancellationToken.None))
            .Callback<int, DispatchSlot, string, ScriptProtocolVersion, ScriptDispatchEndpoint, string, CancellationToken>((_, _, _, protocol, ep, _, _) =>
            {
                recordedProtocols.Add(protocol);
                recordedEndpoints.Add(ep);
            })
            .Returns(Task.CompletedTask);
        store.Setup(s => s.ClearIfCurrentAsync(777, Slot, Moq.It.IsAny<string>(), CancellationToken.None)).Returns(Task.CompletedTask);

        var request = Request();
        request.RequiredDispatchLeaseOwner = "pod-1:run-1";
        request.RequireStrictStopProof = false;
        request.RetainTicketOnTimeout = false;

        var result = await Strategy(store: store.Object).ExecuteScriptAsync(request, CancellationToken.None);

        result.Success.ShouldBeTrue();
        _refresher.RefreshCalls.ShouldBe(1, "only called AFTER V2 start failed to confirm downgrade, never pre-dispatch");
        _v1.StartCalls.ShouldBe(1);
        recordedProtocols.ShouldBe([ScriptProtocolVersion.V2, ScriptProtocolVersion.V1]);
        recordedEndpoints.ShouldAllBe(ep => ep.StopProofRequired == false && ep.StopFenceEpoch == null);
    }

    [Fact]
    public async Task StrictStopProofDispatch_ColdCacheAgainstFencedAgent_BindsStopProofAndEpoch()
    {
        _cache.Invalidate(MachineId);
        var epoch = Guid.NewGuid().ToString("N");
        _refresher.AgentAnswer = new MachineRuntimeCapabilities
        {
            Os = AgentOperatingSystems.Linux,
            SupportedServices = ["IScriptService/v1", ScriptServiceCapabilities.FencedStart, ScriptServiceCapabilities.StopFenceEpochPrefix + epoch]
        };
        var fencedV1 = new Moq.Mock<IAsyncScriptService>();
        fencedV1.Setup(c => c.StartScriptWithFenceAsync(Moq.It.IsAny<StartScriptCommand>(), epoch))
            .ReturnsAsync((StartScriptCommand cmd, string _) => new ScriptStatusResponse(cmd.ScriptTicket, ProcessState.Complete, 0, [], 0));
        fencedV1.Setup(c => c.CompleteScriptAsync(Moq.It.IsAny<CompleteScriptCommand>()))
            .ReturnsAsync((CompleteScriptCommand cmd) => new ScriptStatusResponse(cmd.Ticket, ProcessState.Complete, 0, [], 0));
        var store = new Moq.Mock<IInFlightScriptStore>();
        ScriptDispatchEndpoint recorded = null;
        store.Setup(s => s.RecordEndpointDispatchAsync(777, Slot, Moq.It.IsAny<string>(), ScriptProtocolVersion.V1, Moq.It.IsAny<ScriptDispatchEndpoint>(), "pod-1:run-1", CancellationToken.None))
            .Callback<int, DispatchSlot, string, ScriptProtocolVersion, ScriptDispatchEndpoint, string, CancellationToken>((_, _, _, _, ep, _, _) => recorded = ep)
            .Returns(Task.CompletedTask);
        store.Setup(s => s.ClearIfCurrentAsync(777, Slot, Moq.It.IsAny<string>(), CancellationToken.None)).Returns(Task.CompletedTask);

        var request = Request();
        request.RequiredDispatchLeaseOwner = "pod-1:run-1";
        request.RequireStrictStopProof = true;
        request.RetainTicketOnTimeout = true;

        var result = await Strategy(new FakeClientFactories(fencedV1.Object, _v2), store: store.Object).ExecuteScriptAsync(request, CancellationToken.None);

        result.Success.ShouldBeTrue();
        fencedV1.Verify(c => c.StartScriptWithFenceAsync(Moq.It.IsAny<StartScriptCommand>(), epoch), Moq.Times.Once);
        recorded.ShouldNotBeNull();
        recorded.StopProofRequired.ShouldBe(true);
        recorded.StopFenceEpoch.ShouldBe(epoch);
    }

    [Fact]
    public async Task NormalLeasedDeployment_ColdCacheAgainstFencedAgent_DoesNotBindStopProofOrEpoch()
    {
        _cache.Invalidate(MachineId);
        var epoch = Guid.NewGuid().ToString("N");
        _refresher.AgentAnswer = new MachineRuntimeCapabilities
        {
            Os = AgentOperatingSystems.Linux,
            SupportedServices = ["IScriptService/v1", ScriptServiceCapabilities.FencedStart, ScriptServiceCapabilities.StopFenceEpochPrefix + epoch]
        };
        var store = new Moq.Mock<IInFlightScriptStore>();
        ScriptDispatchEndpoint recorded = null;
        store.Setup(s => s.RecordEndpointDispatchAsync(777, Slot, Moq.It.IsAny<string>(), ScriptProtocolVersion.V1, Moq.It.IsAny<ScriptDispatchEndpoint>(), "pod-1:run-1", CancellationToken.None))
            .Callback<int, DispatchSlot, string, ScriptProtocolVersion, ScriptDispatchEndpoint, string, CancellationToken>((_, _, _, _, ep, _, _) => recorded = ep)
            .Returns(Task.CompletedTask);
        store.Setup(s => s.ClearIfCurrentAsync(777, Slot, Moq.It.IsAny<string>(), CancellationToken.None)).Returns(Task.CompletedTask);

        var request = Request();
        request.RequiredDispatchLeaseOwner = "pod-1:run-1";
        request.RequireStrictStopProof = false;
        request.RetainTicketOnTimeout = false;

        var result = await Strategy(store: store.Object).ExecuteScriptAsync(request, CancellationToken.None);

        result.Success.ShouldBeTrue();
        recorded.ShouldNotBeNull();
        recorded.StopProofRequired.ShouldBe(false);
        recorded.StopFenceEpoch.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalLeasedDeployment_ColdCacheAgainstMacOSFencedAgent_DisablesStopProofOmitsEpochAndDoesNotSetLegacyDispatchOnly(bool v2)
    {
        _cache.Invalidate(MachineId);
        var epoch = Guid.NewGuid().ToString("N");
        var services = new List<string> { "IScriptService/v1", ScriptServiceCapabilities.FencedStart, ScriptServiceCapabilities.StopFenceEpochPrefix + epoch };
        if (v2) services.Add(ScriptServiceCapabilities.V2);
        _refresher.AgentAnswer = new MachineRuntimeCapabilities
        {
            Os = AgentOperatingSystems.MacOS,
            SupportedServices = services
        };
        if (v2) _cache.Store(MachineId, new Dictionary<string, string> { ["os"] = _refresher.AgentAnswer.Os ?? "Linux" }, "2.0.0", _refresher.AgentAnswer.SupportedServices.ToList());
        var store = new Moq.Mock<IInFlightScriptStore>();
        ScriptDispatchEndpoint recorded = null;
        store.Setup(s => s.RecordEndpointDispatchAsync(777, Slot, Moq.It.IsAny<string>(),
                v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1, Moq.It.IsAny<ScriptDispatchEndpoint>(), "pod-1:run-1", CancellationToken.None))
            .Callback<int, DispatchSlot, string, ScriptProtocolVersion, ScriptDispatchEndpoint, string, CancellationToken>((_, _, _, _, ep, _, _) => recorded = ep)
            .Returns(Task.CompletedTask);
        store.Setup(s => s.ClearIfCurrentAsync(777, Slot, Moq.It.IsAny<string>(), CancellationToken.None)).Returns(Task.CompletedTask);

        var request = Request();
        request.RequiredDispatchLeaseOwner = "pod-1:run-1";
        request.RequireStrictStopProof = false;
        request.RetainTicketOnTimeout = false;

        var result = await Strategy(store: store.Object).ExecuteScriptAsync(request, CancellationToken.None);

        result.Success.ShouldBeTrue();
        recorded.ShouldNotBeNull();
        recorded.StopProofRequired.ShouldBe(false);
        recorded.StopFenceEpoch.ShouldBeNull();
        if (v2)
            _v2.StartCommands.ShouldHaveSingleItem().LegacyDispatchOnly.ShouldBeFalse();
        else
            _v1.StartCommands.ShouldHaveSingleItem().LegacyDispatchOnly.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalLeasedDeployment_AgainstRealMacOSTentacleHalibutHost_SucceedsWhileRunbookIsRejected(bool v2)
    {
        using var agentCert = CreateSelfSignedCert("CN=macos-fenced-agent");
        using var serverCert = CreateSelfSignedCert("CN=macos-fenced-server");
        var limits = global::Halibut.Diagnostics.HalibutTimeoutsAndLimits.RecommendedValues();
        var scriptService = new StubTentacleScriptService(v2);
        var capabilities = new Squid.Tentacle.Core.CapabilitiesService(
            new Dictionary<string, string> { ["os"] = AgentOperatingSystems.MacOS },
            advertiseScriptServiceV2: v2);
        await using var host = new Squid.Tentacle.Halibut.TentacleHalibutHost(
            agentCert, scriptService, new Squid.Tentacle.Configuration.TentacleSettings(), capabilities);
        host.StartListening(0, serverCert.Thumbprint);
        await using var server = new HalibutRuntimeBuilder()
            .WithServerCertificate(serverCert)
            .WithHalibutTimeoutsAndLimits(limits)
            .Build();

        var endpoint = new ServiceEndPoint(new Uri($"https://localhost:{host.ListeningPort}/"), agentCert.Thumbprint, limits);
        var capsResponse = await server.CreateAsyncClient<ICapabilitiesService, IAsyncCapabilitiesService>(endpoint)
            .GetCapabilitiesAsync(new CapabilitiesRequest());
        capsResponse.SupportedServices.ShouldContain(ScriptServiceCapabilities.FencedStart);

        _cache.Invalidate(MachineId);
        _refresher.AgentAnswer = new MachineRuntimeCapabilities
        {
            Os = capsResponse.Metadata["os"],
            SupportedServices = capsResponse.SupportedServices
        };

        var realV1 = server.CreateAsyncClient<IScriptService, IAsyncScriptService>(endpoint);
        var realV2 = server.CreateAsyncClient<IScriptServiceV2, IAsyncScriptServiceV2>(endpoint);
        var realFactories = new FakeClientFactories(realV1, realV2);
        var machine = new Machine
        {
            Id = MachineId,
            Name = "macos-tentacle",
            Endpoint = $$"""{"CommunicationStyle":"TentacleListening","Uri":"https://localhost:{{host.ListeningPort}}/","Thumbprint":"{{agentCert.Thumbprint}}"}"""
        };

        // Runbook dispatch to the same real macOS Tentacle must still be rejected before reaching the host.
        var runbookRequest = Request();
        runbookRequest.Machine = machine;
        runbookRequest.RequiredDispatchLeaseOwner = "pod-1:run-rb";
        runbookRequest.RequireStrictStopProof = true;
        runbookRequest.RetainTicketOnTimeout = true;

        var error = await Assert.ThrowsAnyAsync<DeploymentTargetException>(() =>
            Strategy(realFactories).ExecuteScriptAsync(runbookRequest, CancellationToken.None));
        error.Message.ShouldContain("cannot verify that all script descendants stopped");
        scriptService.StartCalls.ShouldBe(0);

        // Normal leased deployment to the same real macOS Tentacle must succeed (LegacyDispatchOnly = false).
        if (v2) _cache.Store(MachineId, new Dictionary<string, string> { ["os"] = _refresher.AgentAnswer.Os ?? "Linux" }, "2.0.0", _refresher.AgentAnswer.SupportedServices.ToList());
        var store = new Moq.Mock<IInFlightScriptStore>();
        ScriptDispatchEndpoint recorded = null;
        store.Setup(s => s.RecordEndpointDispatchAsync(777, Slot, Moq.It.IsAny<string>(),
                v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1, Moq.It.IsAny<ScriptDispatchEndpoint>(), "pod-1:run-deploy", CancellationToken.None))
            .Callback<int, DispatchSlot, string, ScriptProtocolVersion, ScriptDispatchEndpoint, string, CancellationToken>((_, _, _, _, ep, _, _) => recorded = ep)
            .Returns(Task.CompletedTask);
        store.Setup(s => s.ClearIfCurrentAsync(777, Slot, Moq.It.IsAny<string>(), CancellationToken.None)).Returns(Task.CompletedTask);

        var deployRequest = Request();
        deployRequest.Machine = machine;
        deployRequest.RequiredDispatchLeaseOwner = "pod-1:run-deploy";
        deployRequest.RequireStrictStopProof = false;
        deployRequest.RetainTicketOnTimeout = false;

        var result = await Strategy(realFactories, store: store.Object).ExecuteScriptAsync(deployRequest, CancellationToken.None);

        result.Success.ShouldBeTrue();
        scriptService.StartCalls.ShouldBe(1);
        recorded.ShouldNotBeNull();
        recorded.StopProofRequired.ShouldBe(false);
        recorded.StopFenceEpoch.ShouldBeNull();
    }

    [Fact]
    public async Task NormalLeasedDeployment_ResumeOnMacOSFencedAgent_KeepsStopProofDisabled()
    {
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        var endpoint = HalibutMachineExecutionStrategy.ParseMachineEndpoint(_machine);
        var epoch = Guid.NewGuid().ToString("N");
        var record = new InFlightScript(Slot, ticket.TaskId, ScriptProtocolVersion.V2)
        {
            Endpoint = new ScriptDispatchEndpoint(endpoint.BaseUri.AbsoluteUri, endpoint.RemoteThumbprint)
            {
                StopProofRequired = false,
                StopFenceEpoch = null
            }
        };
        var store = new Moq.Mock<IInFlightScriptStore>();
        store.Setup(s => s.TryGetDispatchAsync(777, Slot, CancellationToken.None)).ReturnsAsync(record);
        store.Setup(s => s.ClearIfCurrentAsync(777, Slot, ticket.TaskId, CancellationToken.None)).Returns(Task.CompletedTask);
        _refresher.AgentAnswer = new MachineRuntimeCapabilities
        {
            Os = AgentOperatingSystems.MacOS,
            SupportedServices = ["IScriptService/v1", ScriptServiceCapabilities.V2, ScriptServiceCapabilities.FencedStart, ScriptServiceCapabilities.StopFenceEpochPrefix + epoch]
        };
        _v2.Know(ticket.TaskId);

        var request = Request();
        request.RequiredDispatchLeaseOwner = "pod-1:run-1";
        request.RequireStrictStopProof = false;
        request.RetainTicketOnTimeout = false;

        var result = await Strategy(store: store.Object).ExecuteScriptAsync(request, CancellationToken.None);

        result.Success.ShouldBeTrue();
        request.StopProofRequired.ShouldBe(false);
    }

    [Fact]
    public async Task NormalLeasedDeployment_LegacyAgentUnknownTicketOnResume_ClearsAndDispatchesFresh()
    {
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        var endpoint = HalibutMachineExecutionStrategy.ParseMachineEndpoint(_machine);
        var record = new InFlightScript(Slot, ticket.TaskId, ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint(endpoint.BaseUri.AbsoluteUri, endpoint.RemoteThumbprint)
            {
                StopProofRequired = false,
                StopFenceEpoch = null
            }
        };
        var store = new Moq.Mock<IInFlightScriptStore>();
        store.Setup(s => s.TryGetDispatchAsync(777, Slot, CancellationToken.None)).ReturnsAsync(record);
        store.Setup(s => s.ClearIfCurrentAsync(777, Slot, ticket.TaskId, CancellationToken.None)).Returns(Task.CompletedTask);
        store.Setup(s => s.RecordEndpointDispatchAsync(777, Slot, Moq.It.IsAny<string>(), Moq.It.IsAny<ScriptProtocolVersion>(), Moq.It.IsAny<ScriptDispatchEndpoint>(), "pod-1:run-1", CancellationToken.None))
            .Returns(Task.CompletedTask);
        store.Setup(s => s.ClearIfCurrentAsync(777, Slot, Moq.It.Is<string>(t => t != ticket.TaskId), CancellationToken.None)).Returns(Task.CompletedTask);

        _cache.Invalidate(MachineId);
        var request = Request();
        request.RequiredDispatchLeaseOwner = "pod-1:run-1";
        request.RequireStrictStopProof = false;
        request.RetainTicketOnTimeout = false;

        var result = await Strategy(store: store.Object).ExecuteScriptAsync(request, CancellationToken.None);

        result.Success.ShouldBeTrue();
        _v1.StartCalls.ShouldBe(1);
        store.Verify(s => s.ClearIfCurrentAsync(777, Slot, ticket.TaskId, CancellationToken.None), Moq.Times.Once);
    }

    [Fact]
    public async Task Runbook_UnknownTicketOnResume_WithoutStopConfirmation_ReturnsLostResultAndNeverReruns()
    {
        var ticket = new ScriptTicket(Guid.NewGuid().ToString("N"));
        var endpoint = HalibutMachineExecutionStrategy.ParseMachineEndpoint(_machine);
        var record = new InFlightScript(Slot, ticket.TaskId, ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint(endpoint.BaseUri.AbsoluteUri, endpoint.RemoteThumbprint)
            {
                StopProofRequired = false,
                StopFenceEpoch = null
            }
        };
        var store = new Moq.Mock<IInFlightScriptStore>();
        store.Setup(s => s.TryGetDispatchAsync(777, Slot, CancellationToken.None)).ReturnsAsync(record);
        _refresher.AgentAnswer = V1OnlyAgent();

        var request = Request();
        request.RequiredDispatchLeaseOwner = "pod-1:run-1";
        request.RequireStrictStopProof = true;
        request.RetainTicketOnTimeout = true;

        var result = await Strategy(store: store.Object).ExecuteScriptAsync(request, CancellationToken.None);

        result.Success.ShouldBeFalse();
        result.ExitCode.ShouldBe(ScriptExitCodes.UnknownResult);
        _v1.StartCalls.ShouldBe(0);
    }

    [Fact]
    public async Task LiveRunTimeoutCancel_TransientPendingReply_PollsUntilTerminalStopConfirmed()
    {
        var cancelCalls = 0;
        var v2 = new Moq.Mock<IAsyncScriptServiceV2>();
        v2.Setup(c => c.StartScriptAsync(Moq.It.IsAny<StartScriptCommandV2>()))
            .ReturnsAsync((StartScriptCommandV2 cmd) => new ScriptStatusResponseV2(cmd.ScriptTicket, ScriptStateV2.Running, 0, [], 0));
        v2.Setup(c => c.CancelScriptAsync(Moq.It.IsAny<CancelScriptCommandV2>()))
            .ReturnsAsync((CancelScriptCommandV2 cmd) =>
            {
                cancelCalls++;
                return cancelCalls == 1
                    ? new ScriptStatusResponseV2(cmd.Ticket, ScriptStateV2.Pending, 0, [], 0)
                    : new ScriptStatusResponseV2(cmd.Ticket, ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
                    {
                        StopConfirmed = true,
                        KnownTicketStopConfirmed = true
                    };
            });

        var request = Request();
        request.Timeout = TimeSpan.FromSeconds(-1);
        request.RetainTicketOnTimeout = true;
        _refresher.AgentAnswer = V2Agent();

        var result = await Strategy(new FakeClientFactories(_v1, v2.Object)).ExecuteScriptAsync(request, CancellationToken.None);

        result.ExitCode.ShouldBe(ScriptExitCodes.Timeout);
        result.RemoteStopConfirmed.ShouldBe(true);
        cancelCalls.ShouldBeGreaterThanOrEqualTo(2);
    }

    // ── Resume ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordedMacOSRunbook_IsLeftForStopRecovery(bool v2)
    {
        var protocol = v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1;
        _store.Seed(Slot, "OLD", protocol);
        _refresher.AgentAnswer = new MachineRuntimeCapabilities
        {
            Os = AgentOperatingSystems.MacOS,
            SupportedServices = (v2 ? V2Agent() : V1OnlyAgent()).SupportedServices
        };
        var request = Request();
        request.RequireStrictStopProof = true;
        request.RetainTicketOnTimeout = true;

        var result = await Strategy().ExecuteScriptAsync(request, CancellationToken.None);

        result.RemoteStopConfirmed.ShouldBe(false);
        _store.Recorded(Slot).ShouldBe(protocol);
        _events.ShouldNotContain(item => item.Contains("GetStatus:OLD"));
        _v1.StartCalls.ShouldBe(0);
        _v2.StartCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Resume_V2TicketProbeFails_AgentWithdrewV2_V1KnowsTheTicket_ReattachesOverV1_NeverReruns()
    {
        _refresher.AgentAnswer = V1OnlyAgent();
        _store.Seed(Slot, "OLD", ScriptProtocolVersion.V2);
        _v2.GetStatusFailure = new HalibutClientException("read past the end of the stream");
        _v1.Know("OLD");

        var result = await Strategy().ExecuteScriptAsync(Request(), CancellationToken.None);

        result.Success.ShouldBeTrue();
        _v1.StartCalls.ShouldBe(0, "the unreleased ticket is still live on the agent: observe it, never start a second one");
        _v2.StartCalls.ShouldBe(0);
        _events.ShouldContain(e => e.StartsWith("V1.GetStatus:OLD"));
        _events.ShouldContain(e => e.StartsWith("V1.Complete:OLD"));
        _events.ShouldContain("Store.Clear:42/11/22");
        _breakers.GetOrCreate(MachineId).ConsecutiveFailures.ShouldBe(0);
    }

    [Fact]
    public async Task Resume_V2TicketProbeFails_AgentWithdrewV2_V1DoesNotKnowTheTicket_FailsTheActionAsLost_NeverReruns()
    {
        _refresher.AgentAnswer = V1OnlyAgent();
        _store.Seed(Slot, "OLD", ScriptProtocolVersion.V2);
        _v2.GetStatusFailure = new HalibutClientException("read past the end of the stream");

        var result = await Strategy().ExecuteScriptAsync(Request(), CancellationToken.None);

        result.Success.ShouldBeFalse();
        result.ExitCode.ShouldBe(ScriptExitCodes.UnknownResult);
        result.StderrLines.ShouldHaveSingleItem().ShouldContain("did NOT run it again");
        _v1.StartCalls.ShouldBe(0, "V1 'unknown' for a V2-recorded ticket means released or lost — it may have run, so it is never re-dispatched");
        _v2.StartCalls.ShouldBe(0);
        _events.ShouldContain("Store.Clear:42/11/22", "the outcome is definitive (failed), so the pointer is released and the next resume does not pause again");
        _events.ShouldNotContain(e => e.StartsWith("Store.Record"));
        _breakers.GetOrCreate(MachineId).ConsecutiveFailures.ShouldBe(0);
    }

    [Fact]
    public async Task Resume_V2TicketProbeFails_ButTheAgentStillAdvertisesV2_PausesAgain_PointerPreserved_NoV1Probe()
    {
        _refresher.AgentAnswer = V2Agent();
        _store.Seed(Slot, "OLD", ScriptProtocolVersion.V2);
        _v2.GetStatusFailure = new HalibutClientException("connection reset");

        await Should.ThrowAsync<HalibutClientException>(() => Strategy().ExecuteScriptAsync(Request(), CancellationToken.None));

        _events.ShouldNotContain(e => e.StartsWith("V1."), "a V1 'unknown' would be mapped onto a ticket V2 still owns");
        _events.ShouldNotContain(e => e.StartsWith("Store.Clear") || e.StartsWith("Store.Record"));
        _breakers.GetOrCreate(MachineId).ConsecutiveFailures.ShouldBe(1);
    }

    [Fact]
    public async Task Resume_V2TicketProbeFails_AgentDoesNotAnswerCapabilities_PausesAgain_PointerPreserved()
    {
        _refresher.AgentAnswer = null;
        _store.Seed(Slot, "OLD", ScriptProtocolVersion.V2);
        _v2.GetStatusFailure = new HalibutClientException("unreachable");

        await Should.ThrowAsync<HalibutClientException>(() => Strategy().ExecuteScriptAsync(Request(), CancellationToken.None));

        _events.ShouldNotContain(e => e.StartsWith("V1."));
        _events.ShouldNotContain(e => e.StartsWith("Store.Clear"));
    }

    [Fact]
    public async Task Resume_AfterWithdrawal_TheV1ProbeItselfFailingTransiently_PausesAndPreservesThePointer_NeverFresh()
    {
        _refresher.AgentAnswer = V1OnlyAgent();
        _store.Seed(Slot, "OLD", ScriptProtocolVersion.V2);
        _v2.GetStatusFailure = new HalibutClientException("read past the end of the stream");
        var flaky = new ThrowingV1Agent(new HalibutClientException("down again"));

        await Should.ThrowAsync<HalibutClientException>(() => Strategy(new FakeClientFactories(flaky, _v2)).ExecuteScriptAsync(Request(), CancellationToken.None));

        flaky.StartCalls.ShouldBe(0);
        _events.ShouldNotContain(e => e.StartsWith("Store.Clear") || e.StartsWith("Store.Record"));
    }

    [Fact]
    public async Task Resume_AfterWithdrawal_TheV1ProbeFailingNonTransiently_IsNotReadAsUnknown_NeverFresh()
    {
        // V1 normally treats a non-transient probe failure as "dispatch fresh"; for a ticket V2 recorded that would re-run it.
        _refresher.AgentAnswer = V1OnlyAgent();
        _store.Seed(Slot, "OLD", ScriptProtocolVersion.V2);
        _v2.GetStatusFailure = new HalibutClientException("read past the end of the stream");
        var broken = new ThrowingV1Agent(new InvalidOperationException("v1 broke"));

        await Should.ThrowAsync<InvalidOperationException>(() => Strategy(new FakeClientFactories(broken, _v2)).ExecuteScriptAsync(Request(), CancellationToken.None));

        broken.StartCalls.ShouldBe(0);
        _events.ShouldNotContain(e => e.StartsWith("Store.Clear"));
    }

    [Fact]
    public async Task Resume_V2ProbeFailsNonTransiently_IsNotAProtocolMismatch_NoRefresh_PointerPreserved()
    {
        _refresher.AgentAnswer = V1OnlyAgent();
        _store.Seed(Slot, "OLD", ScriptProtocolVersion.V2);
        _v2.GetStatusFailure = new InvalidOperationException("boom");

        await Should.ThrowAsync<InvalidOperationException>(() => Strategy().ExecuteScriptAsync(Request(), CancellationToken.None));

        _refresher.RefreshCalls.ShouldBe(0);
        _events.ShouldNotContain(e => e.StartsWith("Store.Clear"));
    }

    [Fact]
    public async Task Resume_RecordedV1_ProbeFails_NeverRefreshesCapabilities_BehavesAsBefore()
    {
        _cache.Invalidate(MachineId);
        _refresher.AgentAnswer = V1OnlyAgent();
        _store.Seed(Slot, "OLD", ScriptProtocolVersion.V1);
        var broken = new ThrowingV1Agent(new HalibutClientException("down"));

        await Should.ThrowAsync<HalibutClientException>(() => Strategy(new FakeClientFactories(broken, _v2)).ExecuteScriptAsync(Request(), CancellationToken.None));

        _refresher.RefreshCalls.ShouldBe(0);
    }

    // ── Cancel sent by the observer during a live run ────────────────────────

    // A K8s agent helm-rolled back to V1 mid-run: the observer's cancel over V2 fails, the script (kept by its pod) must still be stopped over V1.
    [Theory]
    [InlineData(typeof(ServiceNotFoundHalibutClientException))]
    [InlineData(typeof(MethodNotFoundHalibutClientException))]
    [InlineData(typeof(HalibutClientException))]
    public async Task LiveRunCancel_OverV2_FailsBecauseTheAgentWasDowngraded_IsRetriedOverV1(Type failure)
    {
        _refresher.AgentAnswer = V1OnlyAgent();
        _v2.CancelFailure = (Exception)Activator.CreateInstance(failure, "no such service");

        await RunUntilCancelledAsync();

        var ticket = _v2.StartCommands.ShouldHaveSingleItem().ScriptTicket.TaskId;
        _events.Where(e => e.Contains("Cancel") || e.StartsWith("Caps.Refresh")).Distinct().ShouldBe(new[] { $"V2.Cancel:{ticket}", $"Caps.Refresh:{MachineId}", $"V1.Cancel:{ticket}" });
    }

    [Fact]
    public async Task LiveRunCancel_OverV2_Fails_WhileTheAgentStillAdvertisesV2_DoesNotFallBack()
    {
        _refresher.AgentAnswer = V2Agent();
        _v2.CancelFailure = new HalibutClientException("connection reset");

        await RunUntilCancelledAsync();

        _refresher.RefreshCalls.ShouldBe(1);
        _events.ShouldNotContain(e => e.StartsWith("V1.Cancel"));
    }

    [Fact]
    public async Task LiveRunCancel_OverV2_Fails_AndTheAgentDoesNotAnswerCapabilities_DoesNotFallBack()
    {
        _refresher.AgentAnswer = null;
        _v2.CancelFailure = new HalibutClientException("unreachable");

        await RunUntilCancelledAsync();

        _events.ShouldNotContain(e => e.StartsWith("V1.Cancel"));
    }

    [Fact]
    public async Task LiveRunCancel_OverV2_FailsWithANonProtocolError_NeverAsksTheAgent()
    {
        _refresher.AgentAnswer = V1OnlyAgent();
        _v2.CancelFailure = new InvalidOperationException("boom");

        await RunUntilCancelledAsync();

        _refresher.RefreshCalls.ShouldBe(0);
        _events.ShouldNotContain(e => e.StartsWith("V1.Cancel"));
    }

    [Fact]
    public async Task LiveRunCancel_OverV2_Succeeding_NeverAsksTheAgentForCapabilities()
    {
        _refresher.AgentAnswer = V1OnlyAgent();

        await RunUntilCancelledAsync();

        _refresher.RefreshCalls.ShouldBe(0);
        _events.ShouldNotContain(e => e.StartsWith("V1.Cancel"));
    }

    // The fall-back shares the canceller's one deadline: a hung capabilities refresh cannot hold the observer past it.
    [Fact]
    public async Task LiveRunCancel_WhoseFallbackHangs_IsAbandonedWithinTheBound_AndNeverThrowsIntoTheDeployment()
    {
        _refresher.AgentAnswer = V1OnlyAgent();
        _refresher.RefreshDelay = Timeout.InfiniteTimeSpan;
        _v2.CancelFailure = new HalibutClientException("unreachable");

        await RunUntilCancelledAsync(HalibutInFlightScriptCanceller.DefaultCancelGrace + TimeSpan.FromSeconds(10));

        _events.ShouldNotContain(e => e.StartsWith("V1.Cancel"));
    }

    // The observer's mid-run cancel runs with the script's own timeout, not the cancel budget, and must still cut a V2 cancel hanging on a rolled-back agent at
    // its share of the one deadline (60s budget + 5s grace - (10s refresh + 5s V1 reserve) = 50s), so the refresh and the V1 cancel keep their reserve. Driven
    // through the real strategy and observer; the budget is long so the retry handler's own real-time attempt bound cannot end the hang first.
    [Fact]
    public async Task LiveRunCancel_OverV2_HangingOnARolledBackAgent_IsCutAtItsShare_AndRetriedOverV1()
    {
        var clock = new VirtualClock();
        _refresher.AgentAnswer = V1OnlyAgent();
        _v2.CancelAnswer = new TaskCompletionSource<ScriptStatusResponseV2>().Task;

        using var cts = new CancellationTokenSource();
        _v2.OnGetStatus = () => cts.Cancel();

        var run = Strategy(time: clock, cancelBudget: TimeSpan.FromSeconds(60)).ExecuteScriptAsync(Request(), cts.Token);

        await WaitUntilAsync(() => clock.ActiveTimers >= 2);
        clock.Advance(TimeSpan.FromSeconds(50) - TimeSpan.FromMilliseconds(1));
        _events.ShouldNotContain(e => e.StartsWith("Caps.Refresh"), "the V2 cancel still has a tick of its share left");

        clock.Advance(TimeSpan.FromMilliseconds(1));

        await Should.ThrowAsync<OperationCanceledException>(() => run).WaitAsync(TimeSpan.FromSeconds(10));

        var ticket = _v2.StartCommands.ShouldHaveSingleItem().ScriptTicket.TaskId;
        _events.ShouldContain($"V1.Cancel:{ticket}");
    }

    // The observer binds stop-retrying (and its liveness handling) only on a client that is IStopRetryingAware: the cancel wrapper must stay transparent to that.
    [Fact]
    public void TheCancelFallbackWrapper_ForwardsTheStopRetryingBindingToTheClientItWraps()
    {
        var inner = new BindingRecordingClient();
        using var stop = new CancellationTokenSource();
        var wrapper = new V1FallbackCancelClient(inner, _ => Task.FromResult<CancelOutcome>(null));

        wrapper.ShouldBeAssignableTo<IStopRetryingAware>();
        ((IStopRetryingAware)wrapper).BindStopRetrying(stop.Token);

        inner.Bound.ShouldBe(stop.Token);
    }

    private sealed class BindingRecordingClient : IScriptAgentClient, IStopRetryingAware
    {
        public CancellationToken Bound { get; private set; }

        public void BindStopRetrying(CancellationToken stopRetrying) => Bound = stopRetrying;

        public Task<AgentScriptStatus> GetStatusAsync(ScriptTicket ticket, long lastLogSequence) => throw new NotSupportedException();

        public Task<AgentScriptStatus> CancelAsync(ScriptTicket ticket, long lastLogSequence) => throw new NotSupportedException();

        public Task<AgentScriptCompletion> CompleteAsync(ScriptTicket ticket, long lastLogSequence) => throw new NotSupportedException();
    }

    private async Task RunUntilCancelledAsync(TimeSpan? bound = null)
    {
        using var cts = new CancellationTokenSource();
        _v2.OnGetStatus = () => cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => Strategy().ExecuteScriptAsync(Request(), cts.Token)).WaitAsync(bound ?? TimeSpan.FromSeconds(10));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private void FailEveryV2Start(Exception failure)
    {
        for (var i = 0; i < 100; i++) _v2.StartFailuresBeforeRunning.Enqueue(failure);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (!condition())
            await Task.Delay(1, bound.Token);
    }

    private HalibutMachineExecutionStrategy Strategy(FakeClientFactories factories = null, TimeProvider time = null,
        TimeSpan? cancelBudget = null, IInFlightScriptStore store = null)
    {
        factories ??= _factories;

        var retry = new RpcRetryHandler(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), cancelBudget ?? TimeSpan.FromSeconds(1), () => _now, (d, _) => { _now += d; return Task.CompletedTask; });
        var observer = new HalibutScriptObserver(new ObserverSettings { InitialPollIntervalMs = 1, MaxPollIntervalMs = 2 });
        var selector = new ScriptDispatcherSelector(new IScriptDispatcher[] { new V1ScriptDispatcher(factories), new V2ScriptDispatcher(factories) }, _cache);

        return new HalibutMachineExecutionStrategy(factories, new CalamariPayloadBuilder(new Moq.Mock<IYamlNuGetPacker>().Object), observer, new HalibutSetting(), _breakers, capabilitiesCache: _cache, inFlightStore: store ?? _store, rpcRetry: retry, dispatcherSelector: selector, capabilitiesRefresher: _refresher, time: time);
    }

    private ScriptExecutionRequest Request() => new()
    {
        Machine = _machine,
        ScriptBody = "echo hi",
        ExecutionMode = ExecutionMode.DirectScript,
        Syntax = ScriptSyntax.Bash,
        ReleaseVersion = "1.0.0",
        ServerTaskId = 777,
        StepId = 11,
        ActionId = 22,
        StepName = "step",
        ActionName = "action",
        Timeout = TimeSpan.FromMinutes(7),
        Variables = new List<Message.Models.Deployments.Variable.VariableDto>()
    };

    /// <summary>A V1 agent every call to which fails: for pinning what a failing V1 probe after a downgrade must (not) mean.</summary>
    private sealed class ThrowingV1Agent : IAsyncScriptService
    {
        private readonly Exception _failure;

        public ThrowingV1Agent(Exception failure) => _failure = failure;

        public int StartCalls { get; private set; }

        public Task<ScriptStatusResponse> StartScriptAsync(StartScriptCommand command)
        {
            StartCalls++;
            throw _failure;
        }

        public Task<ScriptStatusResponse> GetStatusAsync(ScriptStatusRequest request) => throw _failure;

        public Task<ScriptStatusResponse> CancelScriptAsync(CancelScriptCommand command) => throw _failure;

        public Task<ScriptStatusResponse> CompleteScriptAsync(CompleteScriptCommand command) => throw _failure;
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 CreateSelfSignedCert(string subject)
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            subject, rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        return System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);
    }

    private sealed class StubTentacleScriptService : IScriptService, IScriptServiceV2
    {
        private readonly bool _enableV2;

        public StubTentacleScriptService(bool enableV2) => _enableV2 = enableV2;

        public int StartCalls { get; private set; }

        public ScriptStatusResponse StartScript(StartScriptCommand command)
        {
            StartCalls++;
            return new ScriptStatusResponse(command.ScriptTicket, ProcessState.Complete, 0, [], 0);
        }

        public ScriptStatusResponse GetStatus(ScriptStatusRequest request)
            => new(request.Ticket, ProcessState.Complete, 0, [], 0);

        public ScriptStatusResponse CompleteScript(CompleteScriptCommand command)
            => new(command.Ticket, ProcessState.Complete, 0, [], 0);

        public ScriptStatusResponse CancelScript(CancelScriptCommand command)
            => new(command.Ticket, ProcessState.Complete, ScriptExitCodes.Canceled, [], 0);

        public ScriptStatusResponseV2 StartScript(StartScriptCommandV2 command)
        {
            if (!_enableV2) throw new InvalidOperationException("V2 unexpectedly invoked");
            StartCalls++;
            return new ScriptStatusResponseV2(command.ScriptTicket, ScriptStateV2.Completed, 0, [], 0);
        }

        public ScriptStatusResponseV2 GetStatus(ScriptStatusRequestV2 request)
            => new(request.Ticket, ScriptStateV2.Completed, 0, [], 0);

        public ScriptStatusResponseV2 CancelScript(CancelScriptCommandV2 command)
            => new(command.Ticket, ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0);

        public CompleteScriptResponseV2 CompleteScript(CompleteScriptCommandV2 command)
            => new(command.Ticket, CompleteScriptOutcomeV2.Completed, new ScriptStatusResponseV2(command.Ticket, ScriptStateV2.Completed, 0, [], 0));
    }
}
