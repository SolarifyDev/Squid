using System.Collections.Concurrent;
using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Lifecycle.Handlers;
using Squid.Core.Services.DeploymentExecution.Pipeline;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Jobs;
using Squid.Message.Enums.Deployments;

namespace Squid.UnitTests.Services.Deployments.Pipeline;

/// <summary>
/// What a reader that follows a task log by sequence number relies on: numbers continue after the lines a task already has (a resumed run starts a
/// new context), they reach the writer's queue in number order however many threads log at once, and the outcome line is written and every line
/// flushed before the outcome's state write.
/// </summary>
public class DeploymentTaskLogOrderingTests
{
    private const int TaskId = 7;

    [Fact]
    public async Task TheFirstLine_ContinuesAfterTheTasksHighestNumber()
    {
        var writer = new RecordingLogWriter { LastSequence = 41 };
        var logger = LoggerOver(writer);

        await logger.HandleAsync(new TargetPreparingEvent(new DeploymentEventContext { MachineName = "a" }), CancellationToken.None);
        await logger.HandleAsync(new TargetPreparingEvent(new DeploymentEventContext { MachineName = "b" }), CancellationToken.None);

        writer.Enqueued.Select(l => l.Sequence).ShouldBe([42L, 43L]);
        writer.LastSequenceReads.ShouldBe(1, "seeded once per run, not per line");
    }

    [Fact]
    public async Task ConcurrentLines_ReachTheQueue_InNumberOrder()
    {
        var writer = new RecordingLogWriter { JitterBeforeEnqueue = true };
        var logger = LoggerOver(writer);

        await Task.WhenAll(Enumerable.Range(0, 400).Select(i => Task.Run(() => logger.HandleAsync(new TargetPreparingEvent(new DeploymentEventContext { MachineName = $"m{i}" }), CancellationToken.None))));

        var numbers = writer.Enqueued.Select(l => l.Sequence).ToList();

        numbers.Count.ShouldBe(400);
        numbers.ShouldBe(numbers.OrderBy(n => n).ToList(), "a flush commits a prefix of the queue, so the queue must be in number order");
    }

    // Before the write: a provisional line that only names what is being recorded, then every line committed. The definitive line follows the write.
    [Fact]
    public async Task Completing_WritesAProvisionalLine_AndFlushes_TheAnnouncementWritesTheDefinitiveOne()
    {
        var writer = new RecordingLogWriter();
        var logger = LoggerOver(writer);

        await logger.HandleAsync(new DeploymentCompletingEvent(new DeploymentSucceededEvent(new DeploymentEventContext())), CancellationToken.None);

        writer.Journal.ShouldBe(["log:Recording the deployment outcome: Success", "flush"]);

        await logger.HandleAsync(new DeploymentSucceededEvent(new DeploymentEventContext()), CancellationToken.None);

        writer.Enqueued.Select(l => l.Text).ShouldBe(["Recording the deployment outcome: Success", "Deployment completed successfully"]);
    }

    // The write yielded to a racing cancel: the log reads "recording Success", then the cancel that was recorded instead.
    [Fact]
    public async Task AnOutcomeThatYieldsToACancel_ReadsConsistently()
    {
        var (writer, runner) = RunnerOverALogger(DeploymentOutcome.Cancelled);

        await runner.ProcessAsync(TaskId, CancellationToken.None);

        OutcomeLines(writer).ShouldBe(["Recording the deployment outcome: Success", "Deployment was cancelled"]);
    }

    // The run recorded nothing (lost lease, task already finished): no definitive line, only the provisional one.
    [Fact]
    public async Task ARunThatRecordsNothing_WritesNoDefinitiveLine()
    {
        var (writer, runner) = RunnerOverALogger(DeploymentOutcome.NotRecorded);

        await runner.ProcessAsync(TaskId, CancellationToken.None);

        OutcomeLines(writer).ShouldBe(["Recording the deployment outcome: Success"]);
    }

    // The success write failed: nothing says the deployment completed successfully.
    [Fact]
    public async Task AFailedSuccessWrite_NeverSaysTheDeploymentSucceeded()
    {
        var (writer, runner) = RunnerOverALogger(null);

        await Should.ThrowAsync<InvalidOperationException>(() => runner.ProcessAsync(TaskId, CancellationToken.None));

        writer.Enqueued.Select(l => l.Text).ShouldNotContain("Deployment completed successfully");
        OutcomeLines(writer)[0].ShouldBe("Recording the deployment outcome: Success");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRunner_AnnouncesCompleting_BeforeTheOutcomesStateWrite(bool failed)
    {
        var (order, lifecycle, completion) = Recorded();
        var phase = PhaseThat(ctx => ctx.FailureEncountered = failed);

        await RunnerOf(lifecycle, completion, phase).ProcessAsync(TaskId, CancellationToken.None);

        var outcome = failed ? nameof(DeploymentFailedEvent) : nameof(DeploymentSucceededEvent);

        order.ShouldBe([nameof(PackagesReleasedEvent), $"completing:{outcome}", "write", outcome]);
    }

    // The catch paths complete through SafeCompleteAsync: a pause commits its lines before its state write too.
    [Fact]
    public async Task APause_AnnouncesCompleting_BeforeItsStateWrite()
    {
        var (order, lifecycle, completion) = Recorded();
        var phase = PhaseThat(_ => throw new Squid.Core.Services.DeploymentExecution.Exceptions.DeploymentSuspendedException(TaskId, "a test pause"));

        await RunnerOf(lifecycle, completion, phase).ProcessAsync(TaskId, CancellationToken.None);

        order.ShouldBe([$"completing:{nameof(DeploymentPausedEvent)}", "write", nameof(DeploymentPausedEvent)]);
    }

    // The flush is pod-wide and may be slow: the completing step has its own budget, so the state write starts with its full, uncancelled token.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASlowOrThrowingCompletingStep_StillWritesTheOutcome_WithAnUncancelledToken(bool throws)
    {
        var lifecycle = new Mock<IDeploymentLifecycle>();
        var completion = new Mock<IDeploymentCompletionHandler>();
        var writeToken = new CancellationToken(true);

        lifecycle.Setup(l => l.EmitAsync(It.IsAny<DeploymentCompletingEvent>(), It.IsAny<CancellationToken>())).Returns(() => throws ? Task.FromException(new InvalidOperationException("handler failed")) : Task.Delay(Timeout.Infinite));
        completion.Setup(c => c.OnSuccessAsync(It.IsAny<DeploymentTaskContext>(), It.IsAny<CancellationToken>())).Callback<DeploymentTaskContext, CancellationToken>((_, token) => writeToken = token).ReturnsAsync(DeploymentOutcome.Succeeded);

        var runner = new DeploymentPipelineRunner([], lifecycle.Object, completion.Object, new TaskCancellationRegistry(), Mock.Of<IServerTaskDataProvider>(), Mock.Of<ISquidBackgroundJobClient>()) { CompletingBudget = TimeSpan.FromMilliseconds(200) };

        await runner.ProcessAsync(TaskId, CancellationToken.None);

        writeToken.IsCancellationRequested.ShouldBeFalse();
        lifecycle.Verify(l => l.EmitAsync(It.IsAny<DeploymentSucceededEvent>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void TheCompletingBudget_IsTenSeconds() => DeploymentPipelineRunner.DefaultCompletingBudget.ShouldBe(TimeSpan.FromSeconds(10));

    // The lines from the outcome on (the run's own lines, such as the package release, come before it).
    private static List<string> OutcomeLines(RecordingLogWriter writer) => writer.Enqueued.Select(l => l.Text).SkipWhile(t => !t.StartsWith("Recording the deployment outcome", StringComparison.Ordinal)).ToList();

    // A runner whose lifecycle is the real activity logger; the success write answers `written` (null: it throws).
    private static (RecordingLogWriter Writer, DeploymentPipelineRunner Runner) RunnerOverALogger(DeploymentOutcome? written)
    {
        var writer = new RecordingLogWriter();
        var completion = new Mock<IDeploymentCompletionHandler>();
        var success = completion.Setup(c => c.OnSuccessAsync(It.IsAny<DeploymentTaskContext>(), It.IsAny<CancellationToken>()));

        if (written == null) success.ThrowsAsync(new InvalidOperationException("the write failed"));
        else success.ReturnsAsync(written.Value);

        completion.Setup(c => c.OnFailureAsync(It.IsAny<DeploymentTaskContext>(), It.IsAny<Exception>(), It.IsAny<CancellationToken>())).ReturnsAsync(DeploymentOutcome.NotRecorded);

        var lifecycle = new DeploymentLifecyclePublisher([new DeploymentActivityLogger(writer)]);

        return (writer, new DeploymentPipelineRunner([], lifecycle, completion.Object, new TaskCancellationRegistry(), Mock.Of<IServerTaskDataProvider>(), Mock.Of<ISquidBackgroundJobClient>()));
    }

    private static (List<string> Order, Mock<IDeploymentLifecycle> Lifecycle, Mock<IDeploymentCompletionHandler> Completion) Recorded()
    {
        var order = new List<string>();
        var lifecycle = new Mock<IDeploymentLifecycle>();
        var completion = new Mock<IDeploymentCompletionHandler>();

        lifecycle.Setup(l => l.EmitAsync(It.IsAny<DeploymentLifecycleEvent>(), It.IsAny<CancellationToken>())).Callback<DeploymentLifecycleEvent, CancellationToken>((e, _) => order.Add(e is DeploymentCompletingEvent c ? $"completing:{c.Announcement.GetType().Name}" : e.GetType().Name)).Returns(Task.CompletedTask);
        completion.Setup(c => c.OnSuccessAsync(It.IsAny<DeploymentTaskContext>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("write")).ReturnsAsync(DeploymentOutcome.Succeeded);
        completion.Setup(c => c.OnFailureAsync(It.IsAny<DeploymentTaskContext>(), It.IsAny<Exception>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("write")).ReturnsAsync(DeploymentOutcome.Failed);
        completion.Setup(c => c.OnPausedAsync(It.IsAny<DeploymentTaskContext>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("write")).ReturnsAsync(DeploymentOutcome.Paused);

        return (order, lifecycle, completion);
    }

    private static IDeploymentPipelinePhase PhaseThat(Action<DeploymentTaskContext> act)
    {
        var phase = new Mock<IDeploymentPipelinePhase>();

        phase.Setup(p => p.ExecuteAsync(It.IsAny<DeploymentTaskContext>(), It.IsAny<CancellationToken>())).Callback<DeploymentTaskContext, CancellationToken>((ctx, _) => act(ctx)).Returns(Task.CompletedTask);

        return phase.Object;
    }

    private static DeploymentPipelineRunner RunnerOf(Mock<IDeploymentLifecycle> lifecycle, Mock<IDeploymentCompletionHandler> completion, IDeploymentPipelinePhase phase) => new([phase], lifecycle.Object, completion.Object, new TaskCancellationRegistry(), Mock.Of<IServerTaskDataProvider>(), Mock.Of<ISquidBackgroundJobClient>());

    private static DeploymentActivityLogger LoggerOver(RecordingLogWriter writer)
    {
        var logger = new DeploymentActivityLogger(writer);

        logger.Initialize(new DeploymentTaskContext { ServerTaskId = TaskId });

        return logger;
    }

    private sealed class RecordingLogWriter : IDeploymentLogWriter
    {
        private readonly object _gate = new();

        public long LastSequence { get; init; }

        public bool JitterBeforeEnqueue { get; init; }

        public int LastSequenceReads { get; private set; }

        public List<(long Sequence, string Text)> Enqueued { get; } = [];

        public List<string> Journal { get; } = [];

        public Task AddLogAsync(int taskId, long sequenceNumber, ServerTaskLogCategory category, string message, string source, long? activityNodeId = null, DateTimeOffset? occurredAt = null, CancellationToken ct = default)
        {
            // A thread that took its number and was descheduled before enqueueing: what the jitter imitates.
            if (JitterBeforeEnqueue) Thread.SpinWait(Random.Shared.Next(0, 20_000));

            lock (_gate)
            {
                Enqueued.Add((sequenceNumber, message));
                Journal.Add($"log:{message}");
            }

            return Task.CompletedTask;
        }

        public Task AddLogsAsync(int taskId, IReadOnlyCollection<ServerTaskLogWriteEntry> entries, CancellationToken ct = default)
        {
            foreach (var entry in entries) AddLogAsync(taskId, entry.SequenceNumber, entry.Category, entry.MessageText, entry.Source);

            return Task.CompletedTask;
        }

        public Task FlushAsync(CancellationToken ct = default)
        {
            lock (_gate) Journal.Add("flush");

            return Task.CompletedTask;
        }

        public Task<long> GetLastLogSequenceAsync(int taskId, CancellationToken ct = default)
        {
            LastSequenceReads++;

            return Task.FromResult(LastSequence);
        }

        public Task<ActivityLog> AddActivityNodeAsync(int taskId, long? parentId, string name, DeploymentActivityLogNodeType nodeType, DeploymentActivityLogNodeStatus status, int sortOrder, CancellationToken ct = default) => Task.FromResult(new ActivityLog { Id = 1 });

        public Task UpdateActivityNodeStatusAsync(long nodeId, DeploymentActivityLogNodeStatus status, DateTimeOffset? endedAt = null, CancellationToken ct = default) => Task.CompletedTask;

        public Task TryCloseRunningNodesAsync(int taskId) => Task.CompletedTask;

        public Task<List<ActivityLog>> GetTreeByTaskIdAsync(int serverTaskId, CancellationToken ct = default) => Task.FromResult(new List<ActivityLog>());
    }
}
