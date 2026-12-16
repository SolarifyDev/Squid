using Autofac;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Handlers.CommandHandlers.Deployments.ServerTask;
using Squid.Core.Jobs.RecurringJobs;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Message.Commands.Deployments.ServerTask;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;

namespace Squid.UnitTests.Services.Deployments.ServerTask.Lease;

public class ServerTaskLeaseReaperServiceTests
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    private readonly Mock<IServerTaskLeaseDataProvider> _leases = new();
    private readonly Mock<IServerTaskService> _taskService = new();
    private readonly Mock<IDeploymentCheckpointService> _checkpoints = new();
    private readonly Mock<IDeploymentInterruptionService> _interruptions = new();
    private readonly Mock<IInFlightScriptCanceller> _scriptCanceller = new();
    private readonly Mock<IServerTaskLeaseKeeper> _keeper = new();

    public ServerTaskLeaseReaperServiceTests()
    {
        _keeper.Setup(k => k.Start(It.IsAny<int>(), It.IsAny<string>())).Returns(Mock.Of<IServerTaskLease>());
    }

    [Theory]
    [InlineData(TaskState.Executing, TaskState.Paused)]      // a crash must not discard progress: pause, checkpoint kept
    [InlineData(TaskState.Cancelling, TaskState.Cancelled)]  // the cancel was already requested
    [InlineData(TaskState.Paused, null)]                      // needs no live owner
    [InlineData(TaskState.Pending, null)]
    [InlineData(TaskState.Success, null)]
    [InlineData(TaskState.Failed, null)]
    [InlineData(TaskState.Cancelled, null)]
    [InlineData(TaskState.TimedOut, null)]
    public void RecoveryTarget_PerState(string state, string expected)
    {
        ServerTaskLeaseReaperService.RecoveryTarget(state).ShouldBe(expected);
    }

    [Fact]
    public async Task Executing_IsPaused_NeverFailed_CheckpointUntouched_AndALogLineExplainsWhy()
    {
        var task = new StaleServerTask(7, TaskState.Executing, "pod-a:1:x");
        Stale(task);
        Recovers(task, TaskState.Paused, 1);
        _leases.Setup(l => l.GetMaxLogSequenceAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(41);

        var recovered = await Service().ReapStaleAsync();

        recovered.ShouldBe(1);
        _leases.Verify(l => l.RecoverAsync(task, TaskState.Paused, StaleAfter, It.IsAny<CancellationToken>()), Times.Once);
        _leases.Verify(l => l.RecoverAsync(It.IsAny<StaleServerTask>(), It.Is<string>(s => s != TaskState.Paused), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
        _checkpoints.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _taskService.Verify(s => s.AddLogAsync(7, 42, ServerTaskLogCategory.Warning, It.Is<string>(m => m.Contains("pod-a:1:x") && m.Contains("paused") && m.Contains("resume")), ServerTaskLeaseReaperService.LogSource, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Cancelling_IsCancelled_AndItsCheckpointAndInterruptionsAreReleased()
    {
        var task = new StaleServerTask(8, TaskState.Cancelling, "pod-a:1:x");
        Stale(task);
        Recovers(task, TaskState.Cancelled, 1);

        (await Service().ReapStaleAsync()).ShouldBe(1);

        _scriptCanceller.Verify(c => c.CancelAllAsync(8, It.IsAny<CancellationToken>()), Times.Once);
        _scriptCanceller.Verify(c => c.TryCancelAllAndClearAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _interruptions.Verify(i => i.CancelPendingInterruptionsAsync(8, It.IsAny<CancellationToken>()), Times.Once);
        _checkpoints.Verify(c => c.DeleteAsync(8, It.IsAny<CancellationToken>()), Times.Once);
        _taskService.Verify(s => s.AddLogAsync(8, It.IsAny<long>(), ServerTaskLogCategory.Warning, It.Is<string>(m => m.Contains("Cancelled")), It.IsAny<string>(), null, null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SlowStopConfirmation_DoesNotBlockAnotherRecovery()
    {
        var slow = new StaleServerTask(8, TaskState.Cancelling, "pod-a") { ServerTaskType = RunbookTaskTypes.Runbook };
        var ready = new StaleServerTask(9, TaskState.Executing, "pod-b");
        Stale(slow, ready);
        ClaimCancelling(slow.Id);

        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyRecovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _scriptCanceller.Setup(c => c.TryCancelAllAndClearAsync(slow.Id, It.IsAny<CancellationToken>()))
            .Returns<int, CancellationToken>((_, token) =>
            {
                stopStarted.SetResult();
                return releaseStop.Task.WaitAsync(token);
            });
        _leases.Setup(l => l.RecoverAsync(ready, TaskState.Paused, StaleAfter, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                readyRecovered.SetResult();
                return 1;
            });

        var builder = new ContainerBuilder();
        builder.Register(context => Service(context.Resolve<ILifetimeScope>(), runs: Mock.Of<IRunbookRunDataProvider>())).InstancePerLifetimeScope();
        await using var container = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sweep = container.Resolve<ServerTaskLeaseReaperService>().ReapStaleAsync(timeout.Token);

        try
        {
            await stopStarted.Task.WaitAsync(timeout.Token);
            await readyRecovered.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            releaseStop.SetResult(false);
        }

        (await sweep).ShouldBe(1);
        _checkpoints.Verify(c => c.DeleteAsync(slow.Id, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleRunbookCancellation_OnlyReleasesSlotAfterTentacleConfirms(bool confirmed)
    {
        var task = new StaleServerTask(8, TaskState.Cancelling, "old-worker") { ServerTaskType = RunbookTaskTypes.Runbook };
        Stale(task);
        var keeper = new Mock<IServerTaskLeaseKeeper>();
        keeper.Setup(k => k.Start(8, It.IsAny<string>())).Returns(Mock.Of<IServerTaskLease>());
        _leases.Setup(l => l.ClaimRunningAsync(8, It.IsAny<string>(), StaleAfter, It.IsAny<CancellationToken>())).ReturnsAsync(1);
        var order = new List<string>();
        _scriptCanceller.Setup(c => c.TryCancelAllAndClearAsync(8, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("agent")).ReturnsAsync(confirmed);
        _taskService.Setup(s => s.TransitionStateAsync(8, TaskState.Cancelling, TaskState.Cancelled, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("state")).Returns(Task.CompletedTask);
        _checkpoints.Setup(c => c.DeleteAsync(8, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("checkpoint")).Returns(Task.CompletedTask);
        var service = new ServerTaskLeaseReaperService(_leases.Object, _taskService.Object, _checkpoints.Object,
            _interruptions.Object, new ServerTaskLeaseOptions { Stale = StaleAfter }, _scriptCanceller.Object, keeper: keeper.Object,
            runs: Mock.Of<IRunbookRunDataProvider>());

        (await service.ReapStaleAsync()).ShouldBe(confirmed ? 1 : 0);
        order.ShouldBe(confirmed ? ["agent", "state", "checkpoint"] : ["agent"]);
    }

    [Theory]
    [InlineData(TaskState.Executing)]
    [InlineData(TaskState.Cancelling)]
    public async Task ConfirmAndRecover_TransientCancelFailure_DisposesLeaseThenReleasesStaleClaim(string state)
    {
        var task = new StaleServerTask(8, state, "old-worker")
        {
            ServerTaskType = RunbookTaskTypes.Runbook
        };
        Stale(task);

        string claimedOwner = null;
        var order = new List<string>();
        _leases.Setup(l => l.ClaimRunningAsync(8, It.IsAny<string>(), StaleAfter, It.IsAny<CancellationToken>()))
            .Callback<int, string, TimeSpan, CancellationToken>((_, owner, _, _) => claimedOwner = owner)
            .ReturnsAsync(1);
        _leases.Setup(l => l.ReleaseStaleClaimAsync(8, It.IsAny<string>(), StaleAfter, It.IsAny<CancellationToken>()))
            .Callback<int, string, TimeSpan, CancellationToken>((_, owner, _, _) => order.Add($"release:{owner}"))
            .ReturnsAsync(1);

        var lease = new Mock<IServerTaskLease>();
        lease.SetupGet(l => l.IsLost).Returns(false);
        lease.SetupGet(l => l.LostToken).Returns(CancellationToken.None);
        lease.Setup(l => l.DisposeAsync())
            .Callback(() => order.Add("dispose-lease"))
            .Returns(ValueTask.CompletedTask);
        _keeper.Setup(k => k.Start(8, It.IsAny<string>())).Returns(lease.Object);

        _scriptCanceller.Setup(c => c.TryCancelAllAndClearAsync(8, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("cancel"))
            .ReturnsAsync(false);

        var service = new ServerTaskLeaseReaperService(_leases.Object, _taskService.Object, _checkpoints.Object,
            _interruptions.Object, new ServerTaskLeaseOptions { Stale = StaleAfter }, _scriptCanceller.Object,
            keeper: _keeper.Object, runs: Mock.Of<IRunbookRunDataProvider>());

        (await service.ReapStaleAsync()).ShouldBe(0);

        claimedOwner.ShouldNotBeNullOrWhiteSpace();
        order.ShouldBe(["cancel", "dispose-lease", $"release:{claimedOwner}"]);
    }

    [Fact]
    public async Task ConfirmAndRecover_WhenLeaseWasLost_DoesNotReleaseStaleClaim()
    {
        var task = new StaleServerTask(8, TaskState.Cancelling, "old-worker") { ServerTaskType = RunbookTaskTypes.Runbook };
        Stale(task);
        ClaimCancelling(task.Id);

        var lease = new Mock<IServerTaskLease>();
        lease.SetupGet(l => l.IsLost).Returns(true);
        lease.SetupGet(l => l.LostToken).Returns(CancellationToken.None);
        _keeper.Setup(k => k.Start(8, It.IsAny<string>())).Returns(lease.Object);
        _scriptCanceller.Setup(c => c.TryCancelAllAndClearAsync(8, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        (await Service(runs: Mock.Of<IRunbookRunDataProvider>()).ReapStaleAsync()).ShouldBe(0);

        _leases.Verify(l => l.ReleaseStaleClaimAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmAndRecover_WhenRecoverySucceeds_DoesNotReleaseStaleClaim()
    {
        var task = new StaleServerTask(8, TaskState.Cancelling, "old-worker") { ServerTaskType = RunbookTaskTypes.Runbook };
        Stale(task);
        ClaimCancelling(task.Id);
        _scriptCanceller.Setup(c => c.TryCancelAllAndClearAsync(8, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await Service(runs: Mock.Of<IRunbookRunDataProvider>()).ReapStaleAsync()).ShouldBe(1);

        _leases.Verify(l => l.ReleaseStaleClaimAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmAndRecover_TransientCancelFailure_NextSweepRetriesPromptlyWithoutWaitingStaleWindow()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var provider = new InMemoryLeaseProvider(
            id: 42,
            state: TaskState.Cancelling,
            owner: "dead-pod:1",
            renewedAt: now - StaleAfter - TimeSpan.FromMinutes(1),
            clock: () => now,
            serverTaskType: RunbookTaskTypes.Runbook);
        var attempt = 0;
        _scriptCanceller.Setup(c => c.TryCancelAllAndClearAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++attempt >= 2);

        var service = new ServerTaskLeaseReaperService(provider, _taskService.Object, _checkpoints.Object,
            _interruptions.Object, new ServerTaskLeaseOptions { Stale = StaleAfter }, _scriptCanceller.Object,
            keeper: _keeper.Object, runs: Mock.Of<IRunbookRunDataProvider>());

        // Sweep 1: transient cancel failure claims then releases the lease back to stale.
        (await service.ReapStaleAsync()).ShouldBe(0);

        // Sweep 2: only 1 minute later (well inside the 5-minute stale window), the task is immediately retried and recovered.
        now += TimeSpan.FromMinutes(1);
        (await service.ReapStaleAsync()).ShouldBe(1);

        attempt.ShouldBe(2);
        _taskService.Verify(s => s.TransitionStateAsync(42, TaskState.Cancelling, TaskState.Cancelled, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _checkpoints.Verify(c => c.DeleteAsync(42, It.IsAny<CancellationToken>()), Times.Once);
    }

    // Paused/other rows are never recovered even if one slipped into the candidate list.
    [Theory]
    [InlineData(TaskState.Paused)]
    [InlineData(TaskState.Success)]
    public async Task NonRecoverableState_IsNeverRecovered(string state)
    {
        Stale(new StaleServerTask(9, state, "pod-a:1:x"));

        (await Service().ReapStaleAsync()).ShouldBe(0);

        _leases.Verify(l => l.RecoverAsync(It.IsAny<StaleServerTask>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // A renewal that landed between the read and the swap wins: the reaper changes nothing and does no bookkeeping.
    [Fact]
    public async Task LostRace_IsNotCounted_AndDoesNoBookkeeping()
    {
        var task = new StaleServerTask(7, TaskState.Cancelling, "pod-a:1:x");
        Stale(task);
        Recovers(task, TaskState.Cancelled, 0);

        (await Service().ReapStaleAsync()).ShouldBe(0);

        _checkpoints.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _taskService.Verify(s => s.AddLogAsync(It.IsAny<int>(), It.IsAny<long>(), It.IsAny<ServerTaskLogCategory>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OneTaskFailing_DoesNotStopTheRest()
    {
        var bad = new StaleServerTask(1, TaskState.Executing, "a");
        var good = new StaleServerTask(2, TaskState.Executing, "b");
        Stale(bad, good);
        _leases.Setup(l => l.RecoverAsync(bad, It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("db blip"));
        Recovers(good, TaskState.Paused, 1);

        (await Service().ReapStaleAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task BookkeepingFailure_DoesNotUndoOrHideTheRecovery()
    {
        var task = new StaleServerTask(2, TaskState.Executing, "b");
        Stale(task);
        Recovers(task, TaskState.Paused, 1);
        _leases.Setup(l => l.GetMaxLogSequenceAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("log table down"));

        (await Service().ReapStaleAsync()).ShouldBe(1);
    }

    // The owner of a Cancelling task died, so nobody is left to cancel the agent script it was running; the checkpoint deleted next is the only
    // record of the ticket, so the script must be cancelled first.
    [Fact]
    public async Task Cancelling_CancelsTheInFlightAgentScripts_BeforeTheCheckpointIsDeleted()
    {
        var order = new List<string>();
        var task = new StaleServerTask(8, TaskState.Cancelling, "pod-a:1:x");
        Stale(task);
        Recovers(task, TaskState.Cancelled, 1);
        _scriptCanceller.Setup(c => c.CancelAllAsync(8, It.IsAny<CancellationToken>())).Callback(() => order.Add("cancel-scripts")).Returns(Task.CompletedTask);
        _checkpoints.Setup(c => c.DeleteAsync(8, It.IsAny<CancellationToken>())).Callback(() => order.Add("delete-checkpoint")).Returns(Task.CompletedTask);

        await Service().ReapStaleAsync();

        order.ShouldBe(["cancel-scripts", "delete-checkpoint"]);
    }

    // An Executing task is only paused: its script must keep running for the resume to re-attach.
    [Fact]
    public async Task Executing_PausedByTheReaper_NeverCancelsTheAgentScript()
    {
        var task = new StaleServerTask(7, TaskState.Executing, "pod-a:1:x");
        Stale(task);
        Recovers(task, TaskState.Paused, 1);

        await Service().ReapStaleAsync();

        _scriptCanceller.Verify(c => c.CancelAllAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Candidates_AreReadWithTheConfiguredStalenessAndBatchSize()
    {
        _leases.Setup(l => l.GetStaleAsync(It.IsAny<TimeSpan>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await Service().ReapStaleAsync();

        _leases.Verify(l => l.GetStaleAsync(StaleAfter, ServerTaskLeaseOptions.ReaperBatchSize, It.IsAny<CancellationToken>()), Times.Once);
    }

    // The reaper is always on: the DI constructor, given a setting with no configuration at all, still reads candidates with the default staleness.
    [Fact]
    public async Task DefaultSetting_ReapsWithFiveMinuteStaleness_NoDisablePath()
    {
        _leases.Setup(l => l.GetStaleAsync(It.IsAny<TimeSpan>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        await using var scope = new ContainerBuilder().Build();
        var service = new ServerTaskLeaseReaperService(_leases.Object, _taskService.Object, _checkpoints.Object, _interruptions.Object, new Squid.Core.Settings.ServerTask.ServerTaskSetting(), scope);

        await service.ReapStaleAsync();

        _leases.Verify(l => l.GetStaleAsync(TimeSpan.FromSeconds(300), ServerTaskLeaseOptions.ReaperBatchSize, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handler_DispatchesToTheServiceOnce()
    {
        var service = new Mock<IServerTaskLeaseReaperService>();
        service.Setup(s => s.ReapStaleAsync(It.IsAny<CancellationToken>())).ReturnsAsync(3);
        var context = new Mock<Mediator.Net.Context.IReceiveContext<ReapStaleServerTasksCommand>>();
        context.SetupGet(c => c.Message).Returns(new ReapStaleServerTasksCommand());

        var response = await new ReapStaleServerTasksCommandHandler(service.Object).Handle(context.Object, CancellationToken.None);

        response.Data.Recovered.ShouldBe(3);
        service.Verify(s => s.ReapStaleAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // The job id is Hangfire's key for the schedule: renaming it leaves the old schedule running beside the new one.
    [Fact]
    public async Task RecurringJob_IsAThinDispatcher_PinnedEveryMinute()
    {
        var mediator = new Mock<Mediator.Net.IMediator>();
        var job = new ServerTaskLeaseReaperRecurringJob(mediator.Object);

        await job.Execute();

        job.JobId.ShouldBe("server-task-lease-reaper");
        job.CronExpression.ShouldBe("* * * * *");
        mediator.Verify(m => m.SendAsync<ReapStaleServerTasksCommand, ReapStaleServerTasksResponse>(It.IsAny<ReapStaleServerTasksCommand>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private void Stale(params StaleServerTask[] tasks)
        => _leases.Setup(l => l.GetStaleAsync(StaleAfter, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<StaleServerTask>(tasks));

    private void Recovers(StaleServerTask task, string to, int rows)
        => _leases.Setup(l => l.RecoverAsync(task, to, StaleAfter, It.IsAny<CancellationToken>())).ReturnsAsync(rows);

    private ServerTaskLeaseReaperService Service(ILifetimeScope scope = null, IRunbookRunDataProvider runs = null)
        => new(_leases.Object, _taskService.Object, _checkpoints.Object, _interruptions.Object, new ServerTaskLeaseOptions { Stale = StaleAfter }, _scriptCanceller.Object, keeper: _keeper.Object, runs: runs, scope: scope);

    private void ClaimCancelling(int taskId)
        => _leases.Setup(l => l.ClaimRunningAsync(taskId, It.IsAny<string>(), StaleAfter, It.IsAny<CancellationToken>())).ReturnsAsync(1);

    private sealed class InMemoryLeaseProvider(int id, string state, string owner, DateTimeOffset? renewedAt, Func<DateTimeOffset> clock, string serverTaskType = null)
        : IServerTaskLeaseDataProvider
    {
        private string _state = state;
        private string _owner = owner;
        private DateTimeOffset? _renewedAt = renewedAt;

        public Task<int> AcquireAsync(int taskId, string newOwner, TimeSpan staleAfter, CancellationToken ct = default)
            => ClaimRunningAsync(taskId, newOwner, staleAfter, ct);

        public Task<int> ClaimRunningAsync(int taskId, string newOwner, TimeSpan staleAfter, CancellationToken ct = default)
        {
            if (taskId != id || !IsRunning() || !IsStale(staleAfter)) return Task.FromResult(0);
            _owner = newOwner;
            _renewedAt = clock();
            return Task.FromResult(1);
        }

        public Task<int> RenewAsync(int taskId, string currentOwner, CancellationToken ct = default)
        {
            if (taskId != id || _owner != currentOwner || !IsRunning()) return Task.FromResult(0);
            _renewedAt = clock();
            return Task.FromResult(1);
        }

        public Task<int> ReleaseStaleClaimAsync(int taskId, string currentOwner, TimeSpan staleAfter, CancellationToken ct = default)
        {
            if (taskId != id || _owner != currentOwner || !IsRunning()) return Task.FromResult(0);
            _renewedAt = clock() - staleAfter;
            return Task.FromResult(1);
        }

        public Task<List<StaleServerTask>> GetStaleAsync(TimeSpan staleAfter, int take, CancellationToken ct = default)
        {
            var result = new List<StaleServerTask>();
            if (IsRunning() && IsStale(staleAfter))
                result.Add(new StaleServerTask(id, _state, _owner) { ServerTaskType = serverTaskType });
            return Task.FromResult(result);
        }

        public Task<int> RecoverAsync(StaleServerTask task, string toState, TimeSpan staleAfter, CancellationToken ct = default)
            => Task.FromResult(0);

        public Task<long> GetMaxLogSequenceAsync(int taskId, CancellationToken ct = default) => Task.FromResult(0L);

        public Task<int> CountLogsFromSourceAsync(int taskId, string source, CancellationToken ct = default) => Task.FromResult(0);

        private bool IsRunning() => _state == TaskState.Executing || _state == TaskState.Cancelling;

        private bool IsStale(TimeSpan staleAfter) => _renewedAt != null && _renewedAt <= clock() - staleAfter;
    }
}
