using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.LiveEvents;
using Squid.Core.Settings.Mcp;
using Squid.Core.Settings.ServerTask;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.UnitTests.Services.LiveEvents;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.UnitTests.Services.Deployments.ServerTask;

/// <summary>
/// When the wait looks again, and what it tells meanwhile: a change wakes it, on whichever server it was made; however many wait, a change costs one shared read; a caller that hears progress is told the step and the last line.
/// Nobody speaking up for a minute shows that it was the change, and not the next look of its own, that ended a wait.
/// </summary>
public class ServerTaskProgressWakeTests
{
    private const int TaskId = 42;

    private static readonly LiveTopic Topic = LiveTopic.ServerTask(TaskId);
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);

    private readonly Mock<IServerTaskDataProvider> _tasks = new();
    private readonly Mock<IServerTaskLogDataProvider> _logs = new();
    private readonly Mock<IActivityLogDataProvider> _activities = new();
    private readonly FakeLiveRelay.Channel _servers = new();
    private readonly LiveSignal _live;
    private readonly CountingWatcher _watcher;
    private readonly CallProgress _progress = new();
    private readonly List<string> _told = [];

    private volatile TaskCompletionSource _held = new();
    private volatile string _state = "Executing";
    private volatile string _line = "Compiling";

    public ServerTaskProgressWakeTests()
    {
        _held.SetResult();
        _live = new LiveSignal(new FakeLiveRelay(_servers));
        _watcher = new CountingWatcher(_live);
        _tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(TaskId, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            await _held.Task.WaitAsync(Soon);

            return new ServerTaskEntity { Id = TaskId, State = _state };
        });
        _logs.Setup(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _logs.Setup(l => l.GetLatestLogsByTaskAsync(TaskId, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => [new ServerTaskLog { SequenceNumber = 1, MessageText = _line }]);
        _logs.Setup(l => l.GetLastLogPerNodeAsync(TaskId, It.IsAny<IReadOnlyCollection<long>>(), ServerTaskLogCategory.Error, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _activities.Setup(a => a.GetTreeByTaskIdAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync([RunningStep]);
        _activities.Setup(a => a.GetRunningNodesAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync([RunningStep]);
    }

    private static ActivityLog RunningStep => new() { Id = 1, NodeType = DeploymentActivityLogNodeType.Step, Name = "Step 1: Build", SortOrder = 1, Status = DeploymentActivityLogNodeStatus.Running };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AChange_EndsTheWaitAtOnce_WhicheverServerItWasMadeOn(bool untilDone, bool elsewhere)
    {
        var maker = elsewhere ? new LiveSignal(new FakeLiveRelay(_servers)) : _live;
        var wait = WaitAsync(untilDone);
        await _watcher.SleptAsync(1);

        _state = "Success";
        maker.Changed(Topic);

        (await wait.WaitAsync(Soon)).State.ShouldBe("Success");
    }

    // 50 callers on one task, woken by a change that is no news to them: all of them look again, and one read answers them. The first read after the change is held until everyone has asked.
    [Fact]
    public async Task AChangeThatIsNoNews_CostsTwoReadsAtMost_HoweverManyWait()
    {
        const int callers = 50;
        var pulses = new CountedPulses(Pulses());
        var waits = Enumerable.Range(0, callers).Select(_ => WaitAsync(untilDone: true, pulses)).ToList();
        await _watcher.SleptAsync(callers);
        var before = SharedReads();

        _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _live.Changed(Topic);
        await pulses.AskedAsync(2 * callers);
        _held.SetResult();
        await _watcher.SleptAsync(2 * callers);

        (SharedReads() - before).ShouldBeInRange(1, 2);
        _activities.Verify(a => a.GetTreeByTaskIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never, "the whole step tree is only read for the answer");

        _state = "Success";
        _live.Changed(Topic);
        (await Task.WhenAll(waits).WaitAsync(Soon)).ShouldAllBe(u => u.State == "Success");
    }

    [Fact]
    public async Task AChangeDuringTheFirstRead_IsNotMissed()
    {
        _tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var read = new ServerTaskEntity { Id = TaskId, State = _state };

            if (_state == "Success") return read;

            _state = "Success";
            _live.Changed(Topic);

            return read;
        });

        (await WaitAsync(untilDone: true).WaitAsync(Soon)).State.ShouldBe("Success");
    }

    [Fact]
    public async Task ACallerThatHearsProgress_IsToldTheStepAndTheLastLine_EachOnce_AndCleaned()
    {
        _progress.Listen((message, _) =>
        {
            lock (_told) _told.Add(message);

            return Task.CompletedTask;
        });

        var wait = WaitAsync(untilDone: true);

        await _watcher.SleptAsync(1);
        _live.Changed(Topic);
        await _watcher.SleptAsync(2);
        _line = "Linking\u202e\u001b[31m " + new string('x', 5000);
        _live.Changed(Topic);
        await _watcher.SleptAsync(3);
        _state = "Success";
        _live.Changed(Topic);
        await wait.WaitAsync(Soon);

        _told[0].ShouldBe("Step 1: Build — Compiling");
        _told[1].ShouldStartWith("Step 1: Build — Linking");
        _told[1].ShouldNotContain('\u202e');
        _told[1].ShouldNotContain('\u001b');
        _told[1].Length.ShouldBeLessThan(1000);
        _told.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AListenerThatFails_IsLetGo_AndTheWaitGoesOn()
    {
        var heard = 0;

        _progress.Listen((_, _) =>
        {
            heard++;

            throw new InvalidOperationException("the client went away");
        });

        var wait = WaitAsync(untilDone: true);

        await _watcher.SleptAsync(1);
        _line = "Linking";
        _live.Changed(Topic);
        await _watcher.SleptAsync(2);
        _state = "Success";
        _live.Changed(Topic);

        (await wait.WaitAsync(Soon)).State.ShouldBe("Success");
        heard.ShouldBe(1);
    }

    private sealed class CountedPulses(IServerTaskPulses pulses) : IServerTaskPulses
    {
        private readonly SemaphoreSlim _asked = new(0);

        public Task<ServerTaskPulse> ReadAsync(int taskId, CancellationToken ct)
        {
            var pulse = pulses.ReadAsync(taskId, ct);
            _asked.Release();

            return pulse;
        }

        /// <summary>Until this many have asked since the last call.</summary>
        public async Task AskedAsync(int times)
        {
            for (var i = 0; i < times; i++) (await _asked.WaitAsync(Soon)).ShouldBeTrue($"only {i} of {times} asked");
        }
    }

    private ServerTaskPulses Pulses() => TaskPulseFakes.PulsesOver(_tasks.Object, _logs.Object, _activities.Object);

    private int SharedReads() => _activities.Invocations.Count(i => i.Method.Name == nameof(IActivityLogDataProvider.GetRunningNodesAsync));

    private Task<ServerTaskProgressUpdateDto> WaitAsync(bool untilDone, IServerTaskPulses pulses = null)
        => new ServerTaskProgressWaiter(_tasks.Object, _logs.Object, _activities.Object, new ServerTaskStepReader(_logs.Object), new ServerTaskProgressWaitSetting(), new McpSetting(), pulses ?? Pulses(), _watcher, new LiveEventSetting { FallbackReadMilliseconds = 60_000 }, _progress)
            .WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, UntilDone = untilDone, WaitSeconds = 25, AfterSequenceNumber = 1 });
}
