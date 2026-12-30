using System.Linq;
using System.Diagnostics;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.Mcp;
using Squid.Core.Settings.LiveEvents;
using Squid.Core.Settings.ServerTask;
using Squid.Message.Enums.Deployments;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.UnitTests.Services.LiveEvents;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.UnitTests.Services.Deployments.ServerTask;

/// <summary>
/// The wait over mocked reads: it answers at once when there is news (new lines, a finished task), polls until news (a state change, lines that
/// arrive) or the timeout, keeps the caller's cursor, caps the lines it carries and ends with the request's cancellation.
/// </summary>
public class ServerTaskProgressWaiterTests
{
    private const int TaskId = 42;

    private readonly Mock<IServerTaskDataProvider> _tasks = new();
    private readonly Mock<IServerTaskLogDataProvider> _logs = new();
    private readonly Mock<IActivityLogDataProvider> _activities = new();
    private readonly Queue<ServerTaskEntity> _taskReads = new();
    private readonly Queue<List<ServerTaskLog>> _lineReads = new();
    private readonly Queue<List<ServerTaskLog>> _lastLineReads = new();
    private ServerTaskEntity _lastTask;
    private List<ServerTaskLog> _lastLines = [];

    public ServerTaskProgressWaiterTests()
    {
        _tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync(() => _lastTask = _taskReads.Count > 0 ? _taskReads.Dequeue() : _lastTask);
        _logs.Setup(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _lastLines = _lineReads.Count > 0 ? _lineReads.Dequeue() : _lastLines);
        _logs.Setup(l => l.GetLatestLogsByTaskAsync(TaskId, 1, It.IsAny<CancellationToken>())).ReturnsAsync(() => _lastLineReads.Count > 0 ? _lastLineReads.Dequeue() : []);
        _activities.Setup(a => a.GetTreeByTaskIdAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _activities.Setup(a => a.GetRunningNodesAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _logs.Setup(l => l.GetLastLogPerNodeAsync(TaskId, It.IsAny<IReadOnlyCollection<long>>(), ServerTaskLogCategory.Error, It.IsAny<CancellationToken>())).ReturnsAsync([]);
    }

    [Fact]
    public async Task NewLinesAfterTheCursor_AnswerAtOnce_WithTheNextCursor()
    {
        _taskReads.Enqueue(TaskIn("Executing"));
        _lineReads.Enqueue(Lines(11, 12));

        var (update, elapsed) = await TimedWaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, AfterSequenceNumber = 10, WaitSeconds = 20 });

        update.NewLines.Select(l => l.SequenceNumber).ShouldBe([11, 12]);
        update.NextSequenceNumber.ShouldBe(12);
        update.HasMoreLines.ShouldBeFalse();
        update.State.ShouldBe("Executing");
        update.IsCompleted.ShouldBeFalse();
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
        _logs.Verify(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, 10, WaitServerTaskProgressRequest.DefaultTake + 1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NoCursor_ReadsFromTheStartOfTheLog()
    {
        _taskReads.Enqueue(TaskIn("Executing"));
        _lineReads.Enqueue(Lines(1));

        var update = await WaiterWith(10).WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId });

        update.NextSequenceNumber.ShouldBe(1);
        _logs.Verify(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, null, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("Success")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    [InlineData("TimedOut")]
    public async Task AFinishedTask_AnswersAtOnce_EvenWithoutNewLines(string state)
    {
        _taskReads.Enqueue(TaskIn(state));

        var (update, elapsed) = await TimedWaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, AfterSequenceNumber = 5, WaitSeconds = 20 });

        update.IsCompleted.ShouldBeTrue();
        update.State.ShouldBe(state);
        update.NewLines.ShouldBeEmpty();
        update.NextSequenceNumber.ShouldBe(5, "no new lines keeps the caller's cursor");
        update.Progress.ProgressPercentage.ShouldBe(100);
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task NothingHappens_AnswersAtTheTimeout_WithTheSameCursor()
    {
        _taskReads.Enqueue(TaskIn("Executing"));

        var (update, elapsed) = await TimedWaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, AfterSequenceNumber = 7, WaitSeconds = 3 });

        update.NewLines.ShouldBeEmpty();
        update.NextSequenceNumber.ShouldBe(7);
        update.State.ShouldBe("Executing");
        elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(2950));
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        _tasks.Verify(t => t.GetServerTaskByIdNoTrackingAsync(TaskId, It.IsAny<CancellationToken>()), Times.AtLeast(5), "it polled while it waited: without that it reads four times, twice at each end");
    }

    [Fact]
    public async Task LinesThatArriveWhileWaiting_AnswerAtTheNextPoll()
    {
        _taskReads.Enqueue(TaskIn("Executing"));
        _lineReads.Enqueue([]);
        _lineReads.Enqueue(Lines(8));
        _lastLineReads.Enqueue(Lines(7));
        _lastLineReads.Enqueue(Lines(7));
        _lastLineReads.Enqueue(Lines(8));

        var (update, elapsed) = await TimedWaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, AfterSequenceNumber = 7, WaitSeconds = 20 });

        update.NewLines.Select(l => l.SequenceNumber).ShouldBe([8]);
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("Queued", false, "Executing", false)]
    [InlineData("Executing", false, "Paused", false)]
    [InlineData("Executing", false, "Executing", true)]
    public async Task AStateChangeWhileWaiting_AnswersWithoutNewLines(string before, bool pendingBefore, string after, bool pendingAfter)
    {
        _taskReads.Enqueue(TaskIn(before, pendingBefore));
        _taskReads.Enqueue(TaskIn(before, pendingBefore));
        _taskReads.Enqueue(TaskIn(after, pendingAfter));

        var (update, elapsed) = await TimedWaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, WaitSeconds = 20 });

        (update.State, update.HasPendingInterruptions).ShouldBe((after, pendingAfter));
        update.NewLines.ShouldBeEmpty();
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task MoreLinesThanTake_AreCapped_AndSayMoreFollow()
    {
        _taskReads.Enqueue(TaskIn("Executing"));
        _lineReads.Enqueue(Lines(1, 2, 3, 4));

        var update = await WaiterWith(10).WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, Take = 3 });

        update.NewLines.Select(l => l.SequenceNumber).ShouldBe([1, 2, 3]);
        update.HasMoreLines.ShouldBeTrue();
        update.NextSequenceNumber.ShouldBe(3);
        _logs.Verify(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, null, 4, It.IsAny<CancellationToken>()), Times.Once);
    }

    // An MCP answer longer than MaxResultChars is cut; the lines are bounded so the answer, cursor included, stays whole.
    [Fact]
    public async Task LinesBeyondTheCharacterBudget_WaitForTheNextCall_AndTheCursorStopsAtTheLastLineSent()
    {
        _taskReads.Enqueue(TaskIn("Executing"));
        _lineReads.Enqueue(Enumerable.Range(1, 10).Select(n => new ServerTaskLog { ServerTaskId = TaskId, SequenceNumber = n, MessageText = new string('x', 600) }).ToList());

        var update = await WaiterWith(10, maxResultChars: 1).WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId });
        var sent = update.NewLines.Count;

        sent.ShouldBeInRange(1, 9);
        update.HasMoreLines.ShouldBeTrue();
        update.NextSequenceNumber.ShouldBe(update.NewLines[^1].SequenceNumber);
        System.Text.Json.JsonSerializer.Serialize(update.NewLines).Length.ShouldBeLessThanOrEqualTo(ServerTaskProgressWaiter.MinLineBudgetChars);
    }

    [Fact]
    public async Task ALineTooLongForOneAnswer_IsCutAndMarked_SoTheCursorStillAdvances()
    {
        _taskReads.Enqueue(TaskIn("Executing"));
        _lineReads.Enqueue([new ServerTaskLog { ServerTaskId = TaskId, SequenceNumber = 5, MessageText = new string('y', 100_000), Detail = new string('z', 100_000) }]);

        var update = await WaiterWith(10).WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, AfterSequenceNumber = 4 });
        var line = update.NewLines.Single();

        update.NextSequenceNumber.ShouldBe(5);
        line.MessageText.ShouldContain(ServerTaskProgressWaiter.CutMarker);
        line.Detail.ShouldContain(ServerTaskProgressWaiter.CutMarker);
        System.Text.Json.JsonSerializer.Serialize(line).Length.ShouldBeLessThan(McpSetting.DefaultMaxResultChars - ServerTaskProgressWaiter.AnswerHeadroomChars);
    }

    // A client that cuts a long answer keeps its start: the cursor and whether to go on.
    [Fact]
    public void TheCursorAndState_ComeFirst_InTheAnswer()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new Squid.Message.Models.Deployments.ServerTask.ServerTaskProgressUpdateDto());
        var names = System.Text.Json.JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name).Take(4);

        names.ShouldBe(["NextSequenceNumber", "HasMoreLines", "IsCompleted", "State"]);
    }

    [Fact]
    public async Task Cancellation_EndsTheWait()
    {
        _taskReads.Enqueue(TaskIn("Executing"));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var clock = Stopwatch.StartNew();

        await Should.ThrowAsync<OperationCanceledException>(() => WaiterWith(50).WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, WaitSeconds = 20 }, cancellation.Token));

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task NoTaskWithTheId_AnswersNull_WithoutWaiting()
    {
        var (update, elapsed) = await TimedWaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, WaitSeconds = 20 });

        update.ShouldBeNull();
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
        _logs.Verify(l => l.GetLogsByTaskIdAfterSequenceAsync(It.IsAny<int>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheCurrentStep_AndProgress_ComeFromTheActivityTree()
    {
        _taskReads.Enqueue(TaskIn("Executing"));
        _lineReads.Enqueue(Lines(1));
        _activities.Setup(a => a.GetTreeByTaskIdAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync([Node(DeploymentActivityLogNodeType.Task, "Deploy", 0, DeploymentActivityLogNodeStatus.Running), Node(DeploymentActivityLogNodeType.Step, "Step 1: Build", 1, DeploymentActivityLogNodeStatus.Success), Node(DeploymentActivityLogNodeType.Step, "Step 2: Ship", 2, DeploymentActivityLogNodeStatus.Running)]);

        var update = await WaiterWith(10).WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId });

        (update.CurrentStep.Name, update.CurrentStep.Index, update.CurrentStep.Status).ShouldBe(("Step 2: Ship", 2, DeploymentActivityLogNodeStatus.Running));
        update.Progress.ProgressPercentage.ShouldBe(50);
    }

    // The run writes its definitive outcome line after the state write, then marks its task node: a finished task is read again until the node is marked.
    [Fact]
    public async Task AFinishedTaskWhoseNodeStillRuns_IsReadAgain_UntilItsOutcomeLineIsStored()
    {
        var looks = 0;
        _activities.Setup(a => a.GetRunningNodesAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync(() => ++looks < 3 ? [RootNode(DeploymentActivityLogNodeStatus.Running)] : []);
        _logs.Setup(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => looks < 3 ? Lines(5) : Lines(5, 6));
        _taskReads.Enqueue(TaskIn("Success"));

        var update = await WaiterWith(50).WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, AfterSequenceNumber = 4 });

        update.NewLines.Select(l => l.SequenceNumber).ShouldBe([5L, 6L]);
        update.IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task ANodeThatNeverLeavesRunning_CostsOnlyTheSettleBound()
    {
        _activities.Setup(a => a.GetRunningNodesAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync([RootNode(DeploymentActivityLogNodeStatus.Running)]);
        _taskReads.Enqueue(TaskIn("Failed"));

        var clock = Stopwatch.StartNew();
        var update = await new ServerTaskProgressWaiter(_tasks.Object, _logs.Object, _activities.Object, new ServerTaskStepReader(_logs.Object), new ServerTaskProgressWaitSetting { OutcomeSettleMilliseconds = 300 }, new McpSetting(), TaskPulseFakes.PulsesOver(_tasks.Object, _logs.Object, _activities.Object), new LiveSignal(new FakeLiveRelay()), new LiveEventSetting { FallbackReadMilliseconds = 50, MinReadGapMilliseconds = 1 }, new CallProgress()).WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, WaitSeconds = 20 });

        update.IsCompleted.ShouldBeTrue();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void CurrentStep_IsTheHighestRunningStep_ElseTheLastStarted_ElseNone()
    {
        var start = DateTimeOffset.UtcNow;

        ServerTaskProgressWaiter.CurrentStepOf([Node(DeploymentActivityLogNodeType.Step, "a", 1, DeploymentActivityLogNodeStatus.Running), Node(DeploymentActivityLogNodeType.Step, "b", 2, DeploymentActivityLogNodeStatus.Running)]).Name.ShouldBe("b");
        ServerTaskProgressWaiter.CurrentStepOf([Node(DeploymentActivityLogNodeType.Step, "late", 1, DeploymentActivityLogNodeStatus.Success, start.AddSeconds(5)), Node(DeploymentActivityLogNodeType.Step, "early", 2, DeploymentActivityLogNodeStatus.Failed, start)]).Name.ShouldBe("late");
        ServerTaskProgressWaiter.CurrentStepOf([Node(DeploymentActivityLogNodeType.Task, "Deploy", 0, DeploymentActivityLogNodeStatus.Running)]).ShouldBeNull();
    }

    [Theory]
    [InlineData(null, 200)]
    [InlineData(0, 1)]
    [InlineData(50, 50)]
    [InlineData(9999, 500)]
    public void Take_DefaultsAndIsCapped(int? take, int expected) => ServerTaskProgressWaiter.TakeOf(new WaitServerTaskProgressRequest { Take = take }, 200).ShouldBe(expected);

    [Fact]
    public async Task WithoutTake_AnAnswerCarriesAsManyNewLinesAsTheSettingSays()
    {
        _taskReads.Enqueue(TaskIn("Executing"));
        _lineReads.Enqueue(Lines(1, 2, 3, 4));

        var update = await WaiterWith(10, logTailLines: 3).WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId });

        update.NewLines.Select(l => l.SequenceNumber).ShouldBe([1L, 2L, 3L]);
        new McpSetting().LogTailLines.ShouldBe(WaitServerTaskProgressRequest.DefaultTake, "what the request says is its default");
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(20, 20)]
    [InlineData(60, 25)]
    public void WaitSeconds_AreBounded(int waitSeconds, int expected) => ServerTaskProgressWaiter.WaitSecondsOf(new WaitServerTaskProgressRequest { WaitSeconds = waitSeconds }).ShouldBe(expected);

    [Fact]
    public void TheDefaults_ArePinned()
    {
        new WaitServerTaskProgressRequest().WaitSeconds.ShouldBe(20);
        new ServerTaskProgressWaitSetting().ReadGapMilliseconds.ShouldBe(500);
        new ServerTaskProgressWaitSetting().OutcomeSettleMilliseconds.ShouldBe(3000);
    }

    private ServerTaskProgressWaiter WaiterWith(int pollMilliseconds, int maxResultChars = McpSetting.DefaultMaxResultChars, int logTailLines = McpSetting.DefaultLogTailLines) => new(_tasks.Object, _logs.Object, _activities.Object, new ServerTaskStepReader(_logs.Object), new ServerTaskProgressWaitSetting(), new McpSetting { MaxResultChars = maxResultChars, LogTailLines = logTailLines }, TaskPulseFakes.PulsesOver(_tasks.Object, _logs.Object, _activities.Object), new LiveSignal(new FakeLiveRelay()), new LiveEventSetting { FallbackReadMilliseconds = pollMilliseconds, MinReadGapMilliseconds = 1 }, new CallProgress());

    private async Task<(Squid.Message.Models.Deployments.ServerTask.ServerTaskProgressUpdateDto Update, TimeSpan Elapsed)> TimedWaitAsync(WaitServerTaskProgressRequest request)
    {
        var clock = Stopwatch.StartNew();
        var update = await WaiterWith(50).WaitAsync(request);

        return (update, clock.Elapsed);
    }

    private static ServerTaskEntity TaskIn(string state, bool pendingInterruptions = false) => new() { Id = TaskId, State = state, HasPendingInterruptions = pendingInterruptions, StartTime = DateTimeOffset.UtcNow };

    private static List<ServerTaskLog> Lines(params long[] sequenceNumbers) => sequenceNumbers.Select(n => new ServerTaskLog { ServerTaskId = TaskId, SequenceNumber = n, MessageText = $"line {n}", Category = ServerTaskLogCategory.Info }).ToList();

    private static ActivityLog RootNode(DeploymentActivityLogNodeStatus status) => Node(DeploymentActivityLogNodeType.Task, "Deploy", 0, status);

    private static ActivityLog Node(DeploymentActivityLogNodeType type, string name, int sortOrder, DeploymentActivityLogNodeStatus status, DateTimeOffset? startedAt = null) => new() { ServerTaskId = TaskId, NodeType = type, Name = name, SortOrder = sortOrder, Status = status, StartedAt = startedAt ?? DateTimeOffset.UtcNow };
}
