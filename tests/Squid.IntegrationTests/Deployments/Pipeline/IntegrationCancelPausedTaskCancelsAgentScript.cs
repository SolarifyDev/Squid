using Autofac;
using Halibut;
using Halibut.Exceptions;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Pipeline;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Services.Jobs;
using Squid.Core.Settings.Halibut;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Message.Models.Deployments.Execution;
using static Squid.IntegrationTests.Deployments.Pipeline.IntegrationPausePreservesRemoteScript;

namespace Squid.IntegrationTests.Deployments.Pipeline;

/// <summary>
/// Fidelity: HIGH for the server side (real Postgres checkpoint with the in-flight ticket, the DI-resolved <c>ServerTaskControlService</c>, lease reaper,
/// <c>HalibutInFlightScriptCanceller</c>, selector and V1 / V2 dispatchers, and the real pipeline that produces the pause); only the agent RPC is faked.
/// A pause deliberately leaves the agent script running (its ticket stays on the checkpoint). Cancelling that paused task — by the user, or by the
/// lease reaper when the owner of a Cancelling task died — deletes the checkpoint, the only record of the ticket, so the script must be
/// cancelled on its agent first, in the dialect it was started with, and an unreachable agent must never block the cancel.
/// </summary>
public class IntegrationCancelPausedTaskCancelsAgentScript : DeploymentFixtureBase
{
    [Fact]
    public async Task UserCancelOfAPausedTask_CancelsTheStartedV1Script_ThenReleasesTheCheckpoint()
    {
        var seeded = await SeedScriptDeploymentAsync(isRequired: true).ConfigureAwait(false);
        var agents = new Agents();
        await PauseAsync(seeded, agents).ConfigureAwait(false);
        agents.V1.CancelCalls.ShouldBe(0, "the pause itself must leave the script running");

        await Run<IServerTaskControlService>(s => s.CancelTaskAsync(seeded.TaskId), agents.Register).ConfigureAwait(false);

        agents.V1.CancelledTickets.ShouldBe(agents.V1.StartedTickets, "the script the pause left running must be told to cancel, by its own ticket");
        await AssertStateAsync(seeded.TaskId, TaskState.Cancelled).ConfigureAwait(false);
        (await CheckpointAsync(seeded).ConfigureAwait(false)).ShouldBeNull("the checkpoint is released after the cancel");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LegacyAgent_WithoutStopProof_CancelsFreshAndPreUpgradeCheckpoints(bool v2, bool oldCheckpoint)
    {
        var seeded = await SeedScriptDeploymentAsync(isRequired: true).ConfigureAwait(false);
        var agents = new Agents { AgentAdvertisesV2 = v2, AgentRequiresStopProof = false };
        agents.V1.StopConfirmed = agents.V2.StopConfirmed = false;
        agents.V1.KnownTicketStopConfirmed = agents.V2.KnownTicketStopConfirmed = false;
        await PauseAsync(seeded, agents).ConfigureAwait(false);
        var dispatch = InFlightScriptMap.List(await CheckpointAsync(seeded)).ShouldHaveSingleItem();
        dispatch.Endpoint.StopProofRequired.ShouldBe(false);
        if (oldCheckpoint)
        {
            var legacy = InFlightScriptMap.Add("[]", dispatch.Slot, dispatch.Ticket, dispatch.Protocol!.Value);
            await Run<IRepository>(db => db.ExecuteUpdateAsync<DeploymentExecutionCheckpoint>(
                checkpoint => checkpoint.ServerTaskId == seeded.TaskId,
                setters => setters.SetProperty(checkpoint => checkpoint.InFlightScriptsJson, legacy), CancellationToken.None));
        }

        await Run<IServerTaskControlService>(service => service.CancelTaskAsync(seeded.TaskId), agents.Register);

        await AssertStateAsync(seeded.TaskId, TaskState.Cancelled);
        (await CheckpointAsync(seeded)).ShouldBeNull();
    }

    [Theory]
    [InlineData(false, "missing")]
    [InlineData(true, "missing")]
    [InlineData(false, "wrong-epoch")]
    [InlineData(true, "wrong-epoch")]
    [InlineData(false, "wrong-ticket")]
    [InlineData(true, "wrong-ticket")]
    public async Task RunbookReaper_InvalidStopEvidence_RetainsCheckpointAndSlotUntilValidProofArrives(bool v2, string evidence)
    {
        var seeded = await SeedScriptDeploymentAsync(isRequired: true);
        var contender = await SeedScriptDeploymentAsync(isRequired: true);
        var tag = $"stop-proof:{Guid.NewGuid():N}";
        await Run<IRepository>(db => db.ExecuteUpdateAsync<ServerTask>(
            task => task.Id == seeded.TaskId || task.Id == contender.TaskId,
            setters => setters.SetProperty(task => task.ConcurrencyTag, tag), CancellationToken.None));
        var agents = new Agents { AdvertiseV2For = v2 ? seeded.DispatchSlot.MachineId : -1, AgentAdvertisesV2 = v2 };
        await PauseAsync(seeded, agents);
        var dispatch = InFlightScriptMap.List(await CheckpointAsync(seeded)).ShouldHaveSingleItem();
        var strictEndpoint = dispatch.Endpoint! with { StopProofRequired = true, StopFenceEpoch = "published-agent-epoch" };
        var strictJson = InFlightScriptMap.Add("[]", dispatch.Slot, dispatch.Ticket, dispatch.Protocol!.Value, strictEndpoint);
        await Run<IRepository>(db => db.ExecuteUpdateAsync<DeploymentExecutionCheckpoint>(
            checkpoint => checkpoint.ServerTaskId == seeded.TaskId,
            setters => setters.SetProperty(checkpoint => checkpoint.InFlightScriptsJson, strictJson), CancellationToken.None));
        await Run<IRepository>(db => db.ExecuteUpdateAsync<ServerTask>(
            task => task.Id == seeded.TaskId,
            setters => setters.SetProperty(task => task.ServerTaskType, RunbookTaskTypes.Runbook), CancellationToken.None));
        agents.V1.StopConfirmed = agents.V2.StopConfirmed = evidence != "missing";
        agents.V1.KnownTicketStopConfirmed = agents.V2.KnownTicketStopConfirmed = evidence == "wrong-ticket";
        agents.V1.CancelTicketOverride = agents.V2.CancelTicketOverride = evidence == "wrong-ticket" ? "another-ticket" : null;
        agents.V1.StartFenceEpoch = agents.V2.StartFenceEpoch = evidence == "wrong-epoch" ? "replacement-epoch" : null;

        await MakeCancellingWithDeadOwnerAsync(seeded.TaskId);
        await Run<IServerTaskLeaseReaperService, int>(service => service.ReapStaleAsync(), agents.Register);
        await AssertStateAsync(seeded.TaskId, TaskState.Cancelling);
        (await CheckpointAsync(seeded)).ShouldNotBeNull();
        await Should.ThrowAsync<ConcurrencySlotOccupiedException>(() => Run<IServerTaskService>(service =>
            service.TransitionStateAsync(contender.TaskId, TaskState.Pending, TaskState.Executing, "contender")));

        agents.V1.StopConfirmed = agents.V2.StopConfirmed = true;
        agents.V1.KnownTicketStopConfirmed = agents.V2.KnownTicketStopConfirmed = true;
        agents.V1.CancelTicketOverride = agents.V2.CancelTicketOverride = null;
        await MakeCancellingWithDeadOwnerAsync(seeded.TaskId);
        await Run<IServerTaskLeaseReaperService, int>(service => service.ReapStaleAsync(), agents.Register);
        await AssertStateAsync(seeded.TaskId, TaskState.Cancelled);
        (await CheckpointAsync(seeded)).ShouldBeNull();
        await Run<IServerTaskService>(service => service.TransitionStateAsync(contender.TaskId, TaskState.Pending, TaskState.Executing, "contender"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RunbookLegacyCheckpoint_ReaperReleasesOnlyAfterTheAgentProvesItOwnedTheTicket(bool v2, bool initiallyConfirmed)
    {
        var seeded = await SeedScriptDeploymentAsync(isRequired: true).ConfigureAwait(false);
        var agents = new Agents { AdvertiseV2For = v2 ? seeded.DispatchSlot.MachineId : -1, AgentAdvertisesV2 = v2 };
        await PauseAsync(seeded, agents).ConfigureAwait(false);
        var ticket = await CheckpointAsync(seeded).ConfigureAwait(false);
        var dispatch = InFlightScriptMap.List(ticket).ShouldHaveSingleItem();
        var legacy = InFlightScriptMap.Add("[]", dispatch.Slot, dispatch.Ticket, dispatch.Protocol!.Value);

        await Run<IRepository>(db => db.ExecuteUpdateAsync<DeploymentExecutionCheckpoint>(
            checkpoint => checkpoint.ServerTaskId == seeded.TaskId,
            setters => setters.SetProperty(checkpoint => checkpoint.InFlightScriptsJson, legacy),
            CancellationToken.None)).ConfigureAwait(false);
        await Run<IRepository>(db => db.ExecuteUpdateAsync<ServerTask>(
            task => task.Id == seeded.TaskId,
            setters => setters.SetProperty(task => task.ServerTaskType, RunbookTaskTypes.Runbook),
            CancellationToken.None)).ConfigureAwait(false);

        agents.V1.KnownTicketStopConfirmed = agents.V2.KnownTicketStopConfirmed = initiallyConfirmed;
        await MakeCancellingWithDeadOwnerAsync(seeded.TaskId).ConfigureAwait(false);
        await Run<IServerTaskLeaseReaperService, int>(reaper => reaper.ReapStaleAsync(), agents.Register).ConfigureAwait(false);

        if (!initiallyConfirmed)
        {
            await AssertStateAsync(seeded.TaskId, TaskState.Cancelling).ConfigureAwait(false);
            (await CheckpointAsync(seeded).ConfigureAwait(false)).ShouldNotBeNull();
            await MakeCancellingWithDeadOwnerAsync(seeded.TaskId).ConfigureAwait(false);

            agents.V1.KnownTicketStopConfirmed = agents.V2.KnownTicketStopConfirmed = true;
            await Run<IServerTaskLeaseReaperService, int>(reaper => reaper.ReapStaleAsync(), agents.Register).ConfigureAwait(false);
        }

        await AssertStateAsync(seeded.TaskId, TaskState.Cancelled).ConfigureAwait(false);
        (await CheckpointAsync(seeded).ConfigureAwait(false)).ShouldBeNull();
    }

    // Several preserved scripts are cancelled in parallel; their machine lookups share the caller's one scoped DbContext, which EF refuses to use concurrently.
    [Fact]
    public async Task UserCancelOfAPausedTask_WithScriptsOnTwoMachines_CancelsBothAgentScripts()
    {
        var seeded = await SeedScriptDeploymentAsync(isRequired: true, machineCount: 2).ConfigureAwait(false);
        var agents = new Agents();
        await PauseAsync(seeded, agents, scriptCount: 2).ConfigureAwait(false);
        agents.V1.StartedTickets.Count.ShouldBe(2, "both targets dispatched before the pause");

        await Run<IServerTaskControlService>(s => s.CancelTaskAsync(seeded.TaskId), agents.Register).ConfigureAwait(false);

        agents.V1.CancelledTickets.OrderBy(t => t).ShouldBe(agents.V1.StartedTickets.OrderBy(t => t), "every script the pause left running must be cancelled, not just the first lookup to win the DbContext");
        (await CheckpointAsync(seeded).ConfigureAwait(false)).ShouldBeNull();
    }

    [Fact]
    public async Task UserCancelOfAPausedTask_CancelsAV2Script_OverV2Only()
    {
        var seeded = await SeedScriptDeploymentAsync(isRequired: true).ConfigureAwait(false);
        var agents = new Agents { AdvertiseV2For = seeded.DispatchSlot.MachineId, AgentAdvertisesV2 = true };
        await PauseAsync(seeded, agents).ConfigureAwait(false);
        agents.V2.StartedTickets.Count.ShouldBe(1, "the cache advertises V2, so the dispatch went over V2");

        await Run<IServerTaskControlService>(s => s.CancelTaskAsync(seeded.TaskId), agents.Register).ConfigureAwait(false);

        agents.V2.CancelledTickets.ShouldBe(agents.V2.StartedTickets);
        agents.V1.CancelCalls.ShouldBe(0, "a V2 script must be cancelled through V2, never V1");
        await AssertStateAsync(seeded.TaskId, TaskState.Cancelled).ConfigureAwait(false);
    }

    // A cache that no longer advertises V2 (rolled back agent, or a pod that never saw the capabilities) must not redirect the cancel to V1.
    [Fact]
    public async Task TheRecordedVersionWins_OverWhatTheCacheAdvertisesAtCancelTime()
    {
        var seeded = await SeedScriptDeploymentAsync(isRequired: true).ConfigureAwait(false);
        var agents = new Agents { AdvertiseV2For = seeded.DispatchSlot.MachineId, AgentAdvertisesV2 = true };
        await PauseAsync(seeded, agents).ConfigureAwait(false);
        agents.AdvertiseV2For = -1;

        await Run<IServerTaskControlService>(s => s.CancelTaskAsync(seeded.TaskId), agents.Register).ConfigureAwait(false);

        agents.V2.CancelledTickets.ShouldBe(agents.V2.StartedTickets);
        agents.V1.CancelCalls.ShouldBe(0);
    }

    // Agent downgraded out-of-band while the task was paused (script pods survive a helm rollback): the V2 cancel finds no service, the agent
    // answers capabilities without V2, so the same ticket must be cancelled over V1 - not left running while the checkpoint is released.
    [Fact]
    public async Task CancelAfterTheAgentWasDowngraded_CancelsTheV2TicketOverV1()
    {
        var seeded = await SeedScriptDeploymentAsync(isRequired: true).ConfigureAwait(false);
        var agents = new Agents { AdvertiseV2For = seeded.DispatchSlot.MachineId, AgentAdvertisesV2 = true };
        await PauseAsync(seeded, agents).ConfigureAwait(false);
        agents.V2.CancelFailure = new ServiceNotFoundHalibutClientException("no such service");
        agents.AgentAdvertisesV2 = false;

        await Run<IServerTaskControlService>(s => s.CancelTaskAsync(seeded.TaskId), agents.Register).ConfigureAwait(false);

        agents.V1.CancelledTickets.ShouldBe(agents.V2.StartedTickets, "the downgraded agent must be told to cancel the ticket over V1");
        await AssertStateAsync(seeded.TaskId, TaskState.Cancelled).ConfigureAwait(false);
    }

    // A transient V2 failure while the agent still advertises V2 is an outage, not a downgrade: no V1 guess.
    [Fact]
    public async Task TransientV2CancelFailure_WhileTheAgentStillAdvertisesV2_DoesNotFallBackToV1()
    {
        var seeded = await SeedScriptDeploymentAsync(isRequired: true).ConfigureAwait(false);
        var agents = new Agents { AdvertiseV2For = seeded.DispatchSlot.MachineId, AgentAdvertisesV2 = true };
        await PauseAsync(seeded, agents).ConfigureAwait(false);
        agents.V2.CancelFailure = new HalibutClientException("connection reset");

        await Run<IServerTaskControlService>(s => s.CancelTaskAsync(seeded.TaskId), agents.Register).ConfigureAwait(false);

        agents.V1.CancelCalls.ShouldBe(0);
        await AssertStateAsync(seeded.TaskId, TaskState.Cancelled).ConfigureAwait(false);
        (await CheckpointAsync(seeded).ConfigureAwait(false)).ShouldBeNull();
    }

    [Fact]
    public async Task UnreachableAgent_DoesNotBlockTheCancel_TaskStillEndsCancelled_WithinABound()
    {
        var seeded = await SeedScriptDeploymentAsync(isRequired: true).ConfigureAwait(false);
        var agents = new Agents();
        await PauseAsync(seeded, agents).ConfigureAwait(false);
        agents.V1.Unreachable = true;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await Run<IServerTaskControlService>(s => s.CancelTaskAsync(seeded.TaskId), agents.Register).ConfigureAwait(false);

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), "the cancel budget is bounded; the agent being down must not hold the cancel");
        await AssertStateAsync(seeded.TaskId, TaskState.Cancelled).ConfigureAwait(false);
        (await CheckpointAsync(seeded).ConfigureAwait(false)).ShouldBeNull();
    }

    [Fact]
    public async Task ReaperCompletingACancellingTaskWhoseOwnerDied_CancelsTheAgentScript()
    {
        var seeded = await SeedScriptDeploymentAsync(isRequired: true).ConfigureAwait(false);
        var agents = new Agents();
        await PauseAsync(seeded, agents).ConfigureAwait(false);
        await MakeCancellingWithDeadOwnerAsync(seeded.TaskId).ConfigureAwait(false);

        var recovered = await Run<IServerTaskLeaseReaperService, int>(s => s.ReapStaleAsync(), agents.Register).ConfigureAwait(false);

        recovered.ShouldBeGreaterThanOrEqualTo(1);
        agents.V1.CancelledTickets.ShouldBe(agents.V1.StartedTickets, "the dead owner can no longer cancel its script; the reaper must, before deleting the only record of the ticket");
        await AssertStateAsync(seeded.TaskId, TaskState.Cancelled).ConfigureAwait(false);
        (await CheckpointAsync(seeded).ConfigureAwait(false)).ShouldBeNull();
    }

    // Stop the job host once every expected script is polling and its ticket has been recorded.
    private async Task PauseAsync(SeededDeployment seeded, Agents agents, int scriptCount = 1)
    {
        using var shutdown = new CancellationTokenSource();
        var polledTickets = new HashSet<string>();
        agents.ScriptPolled = ticket =>
        {
            lock (polledTickets)
            {
                if (!polledTickets.Add(ticket) || polledTickets.Count != scriptCount) return;
            }

            shutdown.Cancel();
        };

        await Run<ILifetimeScope>(async scope =>
        {
            var runner = new DeploymentPipelineRunner(
                scope.Resolve<IEnumerable<IDeploymentPipelinePhase>>(),
                scope.Resolve<IDeploymentLifecycle>(),
                scope.Resolve<IDeploymentCompletionHandler>(),
                scope.Resolve<ITaskCancellationRegistry>(),
                scope.Resolve<IServerTaskDataProvider>(),
                scope.Resolve<ISquidBackgroundJobClient>());

            await Should.ThrowAsync<OperationCanceledException>(() =>
                runner.ProcessAsync(seeded.TaskId, shutdown.Token).WaitAsync(TimeSpan.FromSeconds(60))).ConfigureAwait(false);
        }, extraRegistration: agents.Register).ConfigureAwait(false);

        await AssertStateAsync(seeded.TaskId, TaskState.Paused).ConfigureAwait(false);
        (await CheckpointAsync(seeded).ConfigureAwait(false)).ShouldNotBeNull("the paused task must keep its in-flight ticket");
    }

    private Task MakeCancellingWithDeadOwnerAsync(int taskId)
        => Run<IRepository>(async repository =>
        {
            await repository.ExecuteUpdateAsync<ServerTask>(
                t => t.Id == taskId,
                s => s.SetProperty(t => t.State, TaskState.Cancelling).SetProperty(t => t.LeaseOwner, "dead-pod:1:x").SetProperty(t => t.LeaseRenewedAt, DateTimeOffset.UtcNow.AddHours(-1)),
                CancellationToken.None).ConfigureAwait(false);
        });

    private Task AssertStateAsync(int taskId, string expected)
        => Run<IServerTaskDataProvider>(async provider =>
        {
            var task = await provider.GetServerTaskByIdAsync(taskId, CancellationToken.None).ConfigureAwait(false);

            task.State.ShouldBe(expected);
        });

    private Task<string> CheckpointAsync(SeededDeployment seeded)
        => Run<IDeploymentCheckpointService, string>(async checkpoints =>
        {
            var checkpoint = await checkpoints.LoadAsync(seeded.TaskId).ConfigureAwait(false);

            return checkpoint?.InFlightScriptsJson;
        });

    private sealed class Agents : IHalibutClientFactory, IScriptServiceV2ClientFactory
    {
        public CancelRecordingV1Agent V1 { get; }
        public CancelRecordingV2Agent V2 { get; }
        public Action<string> ScriptPolled { get; set; }
        public int AdvertiseV2For { get; set; } = -1;
        public volatile bool AgentAdvertisesV2;
        public bool AgentRequiresStopProof { get; set; } = true;

        public Agents()
        {
            V1 = new(ticket => ScriptPolled?.Invoke(ticket));
            V2 = new(ticket => ScriptPolled?.Invoke(ticket));
        }

        public void Register(ContainerBuilder b)
        {
            var cache = new InMemoryMachineRuntimeCapabilitiesCache();
            if (AdvertiseV2For > 0) cache.Store(AdvertiseV2For, new Dictionary<string, string> { ["os"] = "Linux" }, "2.0.0", new[] { "IScriptService/v1", ScriptServiceCapabilities.V2 });

            b.RegisterInstance(cache).As<IMachineRuntimeCapabilitiesCache>().SingleInstance();
            b.RegisterInstance(this).As<IHalibutClientFactory>().As<IScriptServiceV2ClientFactory>().SingleInstance();

            // Short cancel budget so the unreachable-agent case is bounded in seconds, not the 20s default.
            b.RegisterInstance(new HalibutSetting { RpcRetry = new RpcRetrySettings { CancelBudgetSeconds = 2 } }).AsSelf().SingleInstance();
        }

        public IAsyncScriptService CreateClient(ServiceEndPoint endpoint) => V1;

        public IAsyncScriptServiceV2 CreateScriptServiceV2Client(ServiceEndPoint endpoint) => V2;

        public IAsyncCapabilitiesService CreateCapabilitiesClient(ServiceEndPoint endpoint) => new CapabilitiesAgent(this);

        public IAsyncClientFileTransferService CreateFileTransferClient(ServiceEndPoint endpoint) => throw new NotSupportedException();
    }

    // What the agent answers when asked what it speaks now.
    private sealed class CapabilitiesAgent(Agents agents) : IAsyncCapabilitiesService
    {
        public Task<CapabilitiesResponse> GetCapabilitiesAsync(CapabilitiesRequest request)
        {
            var services = new List<string> { "IScriptService/v1" };
            if (agents.AgentAdvertisesV2) services.Add(ScriptServiceCapabilities.V2);
            if (agents.AgentRequiresStopProof) services.Add(ScriptServiceCapabilities.StopFenceEpochPrefix + "published-agent-epoch");
            return Task.FromResult(new CapabilitiesResponse { AgentVersion = "2.0.0", SupportedServices = services });
        }
    }

    // Script stays Running and records every CancelScript.
    private sealed class CancelRecordingV1Agent(Action<string> onPoll) : IAsyncScriptService
    {
        public string CancelTicketOverride { get; set; }
        public string StartFenceEpoch { get; set; }
        public bool StopConfirmed { get; set; } = true;
        public bool KnownTicketStopConfirmed { get; set; } = true;
        public List<string> StartedTickets { get; } = new();
        public List<string> CancelledTickets { get; } = new();
        public int CancelCalls => CancelledTickets.Count;
        public volatile bool Unreachable;

        public Task<ScriptStatusResponse> StartScriptAsync(StartScriptCommand command)
        {
            lock (StartedTickets) StartedTickets.Add(command.ScriptTicket.TaskId);

            return Task.FromResult(Resp(command.ScriptTicket, ProcessState.Running));
        }

        public Task<ScriptStatusResponse> GetStatusAsync(ScriptStatusRequest request)
        {
            onPoll(request.Ticket.TaskId);

            return Task.FromResult(Resp(request.Ticket, ProcessState.Running));
        }

        public Task<ScriptStatusResponse> CompleteScriptAsync(CompleteScriptCommand command) => Task.FromResult(Resp(command.Ticket, ProcessState.Complete));

        public Task<ScriptStatusResponse> CancelScriptAsync(CancelScriptCommand command)
        {
            if (Unreachable) throw new HalibutClientException("agent unreachable");

            lock (CancelledTickets) CancelledTickets.Add(command.Ticket.TaskId);

            return Task.FromResult(new ScriptStatusResponse(CancelTicketOverride == null ? command.Ticket : new ScriptTicket(CancelTicketOverride), ProcessState.Complete, 0, new List<ProcessOutput>(), 0)
            {
                StopConfirmed = StopConfirmed,
                KnownTicketStopConfirmed = KnownTicketStopConfirmed,
                StartFenceEpoch = StartFenceEpoch
            });
        }

        private static ScriptStatusResponse Resp(ScriptTicket ticket, ProcessState state) => new(ticket, state, 0, new List<ProcessOutput>(), 0);
    }

    private sealed class CancelRecordingV2Agent(Action<string> onPoll) : IAsyncScriptServiceV2
    {
        public string CancelTicketOverride { get; set; }
        public string StartFenceEpoch { get; set; }
        public bool StopConfirmed { get; set; } = true;
        public bool KnownTicketStopConfirmed { get; set; } = true;
        public List<string> StartedTickets { get; } = new();
        public List<string> CancelledTickets { get; } = new();
        public volatile Exception CancelFailure;

        public Task<ScriptStatusResponseV2> StartScriptAsync(StartScriptCommandV2 command)
        {
            lock (StartedTickets) if (!StartedTickets.Contains(command.ScriptTicket.TaskId)) StartedTickets.Add(command.ScriptTicket.TaskId);

            return Task.FromResult(Resp(command.ScriptTicket, ScriptStateV2.Running));
        }

        public Task<ScriptStatusResponseV2> GetStatusAsync(ScriptStatusRequestV2 request)
        {
            onPoll(request.Ticket.TaskId);

            return Task.FromResult(Resp(request.Ticket, ScriptStateV2.Running));
        }

        public Task<ScriptStatusResponseV2> CancelScriptAsync(CancelScriptCommandV2 command)
        {
            if (CancelFailure != null) throw CancelFailure;

            lock (CancelledTickets) CancelledTickets.Add(command.Ticket.TaskId);

            return Task.FromResult(new ScriptStatusResponseV2(CancelTicketOverride == null ? command.Ticket : new ScriptTicket(CancelTicketOverride), ScriptStateV2.Completed, 0, new List<ProcessOutput>(), 0)
            {
                StopConfirmed = StopConfirmed,
                KnownTicketStopConfirmed = KnownTicketStopConfirmed,
                StartFenceEpoch = StartFenceEpoch
            });
        }

        public Task<CompleteScriptResponseV2> CompleteScriptAsync(CompleteScriptCommandV2 command)
            => Task.FromResult(new CompleteScriptResponseV2(command.Ticket, CompleteScriptOutcomeV2.Completed, Resp(command.Ticket, ScriptStateV2.Completed)));

        private static ScriptStatusResponseV2 Resp(ScriptTicket ticket, ScriptStateV2 state) => new(ticket, state, 0, new List<ProcessOutput>(), 0);
    }
}
