using Squid.Core.Services.AiAgents;
using System.Diagnostics;
using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Identity;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.Mcp;
using Squid.Core.Settings.LiveEvents;
using Squid.Core.Settings.ServerTask;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.UnitTests.Services.LiveEvents;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.UnitTests.Services.Deployments.ServerTask;

/// <summary>
/// The wait that ends only when the task has finished or needs a person (<c>untilDone</c>): it ignores new log lines, answers with the end of the log and not the whole of it, is bound by the request's seconds for every caller but the in-product
/// assistant (whose calls have no HTTP limit), and ends with the caller's cancellation at once. The call without it is unchanged (ServerTaskProgressWaiterTests).
/// </summary>
public class ServerTaskProgressUntilDoneTests
{
    private const int TaskId = 42;

    private readonly Mock<IServerTaskDataProvider> _tasks = new();
    private readonly Mock<IServerTaskLogDataProvider> _logs = new();
    private readonly Mock<IActivityLogDataProvider> _activities = new();
    private readonly Queue<ServerTaskEntity> _taskReads = new();
    private ServerTaskEntity _lastTask;

    public ServerTaskProgressUntilDoneTests()
    {
        _tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync(() => _lastTask = _taskReads.Count > 0 ? _taskReads.Dequeue() : _lastTask);
        _logs.Setup(l => l.GetLatestLogsByTaskAsync(TaskId, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync((int _, int take, CancellationToken _) => Lines(Enumerable.Range(1, 100).Select(n => (long)n).TakeLast(take).ToArray()));
        _logs.Setup(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Lines(1));
        _activities.Setup(a => a.GetTreeByTaskIdAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _activities.Setup(a => a.GetRunningNodesAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _logs.Setup(l => l.GetLastLogPerNodeAsync(TaskId, It.IsAny<IReadOnlyCollection<long>>(), ServerTaskLogCategory.Error, It.IsAny<CancellationToken>())).ReturnsAsync([]);
    }

    private ServerTaskProgressWaiter Waiter(CallerOrigin origin = CallerOrigin.None, int pollMilliseconds = 20, bool httpBound = false)
    {
        var run = new Mock<IAssistantRunAccessor>();

        run.Setup(r => r.HttpBound).Returns(httpBound);

        var provenance = new Mock<IRequestProvenanceAccessor>();

        provenance.Setup(p => p.Current).Returns(RequestProvenance.Server with { Origin = origin });

        return new ServerTaskProgressWaiter(_tasks.Object, _logs.Object, _activities.Object, new ServerTaskStepReader(_logs.Object), new ServerTaskProgressWaitSetting(), new McpSetting(), TaskPulseFakes.PulsesOver(_tasks.Object, _logs.Object, _activities.Object), new LiveSignal(new FakeLiveRelay()), new LiveEventSetting { FallbackReadMilliseconds = pollMilliseconds, MinReadGapMilliseconds = 1 }, new CallProgress(), provenance.Object, run.Object);
    }

    private static WaitServerTaskProgressRequest Request(int waitSeconds = 20, int? take = null) => new() { TaskId = TaskId, UntilDone = true, WaitSeconds = waitSeconds, Take = take };

    [Fact]
    public async Task ItKeepsWaitingThroughNewLines_AndAnswersWhenTheTaskFinishes_WithItsFinalStateAndTheEndOfTheLog()
    {
        for (var i = 0; i < 5; i++) _taskReads.Enqueue(TaskIn("Executing"));

        _taskReads.Enqueue(TaskIn("Success"));

        var update = await Waiter().WaitAsync(Request(), CancellationToken.None);

        update.IsCompleted.ShouldBeTrue();
        update.State.ShouldBe("Success");
        update.NewLines.Count.ShouldBe(WaitServerTaskProgressRequest.DefaultUntilDoneTake, "the end of the log, not the whole of it");
        update.NewLines.Select(l => l.SequenceNumber).ShouldBe(Enumerable.Range(71, 30).Select(n => (long)n));
        update.NextSequenceNumber.ShouldBe(100);
        update.HasMoreLines.ShouldBeFalse();
        _tasks.Verify(t => t.GetServerTaskByIdNoTrackingAsync(TaskId, It.IsAny<CancellationToken>()), Times.AtLeast(6));
        _logs.Verify(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, It.IsAny<long?>(), It.Is<int>(t => t > 2), It.IsAny<CancellationToken>()), Times.Never, "the log is never read from the start, page by page");
    }

    [Fact]
    public async Task TakeSetsHowManyLastLinesComeBack()
    {
        _taskReads.Enqueue(TaskIn("Failed"));

        var update = await Waiter().WaitAsync(Request(take: 5), CancellationToken.None);

        update.NewLines.Select(l => l.SequenceNumber).ShouldBe([96L, 97, 98, 99, 100]);
    }

    [Theory]
    [InlineData("Executing", true)]
    [InlineData("Paused", false)]
    public async Task ATaskThatNeedsAPerson_AnswersAtOnce_WhetherItIsAnInterruptionOrPaused(string state, bool interruptions)
    {
        _taskReads.Enqueue(TaskIn(state, interruptions));

        var clock = Stopwatch.StartNew();
        var update = await Waiter().WaitAsync(Request(), CancellationToken.None);

        update.IsCompleted.ShouldBeFalse();
        update.HasPendingInterruptions.ShouldBe(interruptions);
        update.State.ShouldBe(state);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), "it would wait for 20 seconds");
    }

    [Fact]
    public async Task ForEveryCallerButTheAssistant_TheWaitIsBoundBySeconds_AndAnswersNotCompleted()
    {
        _taskReads.Enqueue(TaskIn("Executing"));

        var clock = Stopwatch.StartNew();
        var update = await Waiter(CallerOrigin.AiAgentKey).WaitAsync(Request(waitSeconds: 1), CancellationToken.None);

        update.IsCompleted.ShouldBeFalse();
        clock.Elapsed.ShouldBeInRange(TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(4));
    }

    // A harness on a person's computer calls through /mcp with the assistant's origin, but its proxy and the harness cut a call off: the wait is capped as for any other MCP client ("still running, call again"), never 30 minutes.
    [Fact]
    public async Task ForTheAssistantsCallMadeOverHttpByAHarness_TheWaitIsBoundBySeconds_AndAnswersNotCompleted()
    {
        _taskReads.Enqueue(TaskIn("Executing"));

        var clock = Stopwatch.StartNew();
        var update = await Waiter(CallerOrigin.Assistant, httpBound: true).WaitAsync(Request(waitSeconds: 1), CancellationToken.None);

        update.IsCompleted.ShouldBeFalse();
        clock.Elapsed.ShouldBeInRange(TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task ForTheAssistant_TheWaitIsNotBoundByTheSeconds_AndCancellingTheRunEndsItAtOnce()
    {
        _taskReads.Enqueue(TaskIn("Executing"));

        using var cts = new CancellationTokenSource();
        var waiting = Waiter(CallerOrigin.Assistant).WaitAsync(Request(waitSeconds: 1), cts.Token);

        await Task.Delay(TimeSpan.FromMilliseconds(1800));

        waiting.IsCompleted.ShouldBeFalse("past the one second it asked for: an in-process call has no HTTP limit");

        var clock = Stopwatch.StartNew();

        cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ForTheAssistant_TheTaskFinishingEndsTheLongWait()
    {
        _taskReads.Enqueue(TaskIn("Executing"));

        var waiting = Waiter(CallerOrigin.Assistant).WaitAsync(Request(waitSeconds: 1), CancellationToken.None);

        await Task.Delay(1300);
        _taskReads.Enqueue(TaskIn("Success"));

        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).State.ShouldBe("Success");
    }

    [Fact]
    public async Task ATaskThatDoesNotExist_AnswersNull()
    {
        _tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync((ServerTaskEntity)null);

        (await Waiter().WaitAsync(Request(), CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public void TheEndOfTheLog_ThatFitsTheBudget_KeepsTheLastLinesInOrder_NotTheFirst()
    {
        var lines = Enumerable.Range(1, 10).Select(n => new ServerTaskLogElementDto { SequenceNumber = n, MessageText = new string('x', 200) }).ToList();
        var fromStart = ServerTaskProgressWaiter.WithinBudget(lines, 1000);
        var fromEnd = ServerTaskProgressWaiter.WithinBudgetFromEnd(lines, 1000);

        fromEnd.Count.ShouldBe(fromStart.Count);
        fromEnd.Count.ShouldBeLessThan(10);
        fromEnd.Last().SequenceNumber.ShouldBe(10);
        fromEnd.Select(l => l.SequenceNumber).ShouldBe(fromEnd.Select(l => l.SequenceNumber).OrderBy(n => n));
    }

    [Fact]
    public void WithoutUntilDone_TheRequestIsAsItWas()
    {
        new WaitServerTaskProgressRequest().UntilDone.ShouldBeFalse();
        WaitServerTaskProgressRequest.MaxWaitSeconds.ShouldBe(25);
    }

    private static ServerTaskEntity TaskIn(string state, bool pendingInterruptions = false) => new() { Id = TaskId, State = state, HasPendingInterruptions = pendingInterruptions, StartTime = DateTimeOffset.UtcNow };

    private static List<ServerTaskLog> Lines(params long[] sequenceNumbers) => sequenceNumbers.Select(n => new ServerTaskLog { ServerTaskId = TaskId, SequenceNumber = n, MessageText = $"line {n}", Category = ServerTaskLogCategory.Info }).ToList();
}
