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
/// When the wait reads again, and what it tells meanwhile: a change wakes it, a quiet task is hardly read, a busy one no more often than the gap; a caller that hears progress is told the step and the last line, and nothing is read
/// for that when nobody hears it.
/// </summary>
public class ServerTaskProgressWakeTests
{
    private const int TaskId = 42;

    private static readonly LiveTopic Topic = LiveTopic.ServerTask(TaskId);
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private readonly Mock<IServerTaskDataProvider> _tasks = new();
    private readonly Mock<IServerTaskLogDataProvider> _logs = new();
    private readonly Mock<IActivityLogDataProvider> _activities = new();
    private readonly LiveSignal _live = new(new FakeLiveRelay());
    private readonly CallProgress _progress = new();
    private readonly List<string> _told = [];

    private volatile string _state = "Executing";
    private volatile string _line = "Compiling";
    private int _reads;

    public ServerTaskProgressWakeTests()
    {
        _tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            Interlocked.Increment(ref _reads);

            return new ServerTaskEntity { Id = TaskId, State = _state };
        });
        _logs.Setup(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _logs.Setup(l => l.GetLatestLogsByTaskAsync(TaskId, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => [new ServerTaskLog { SequenceNumber = 1, MessageText = _line }]);
        _logs.Setup(l => l.GetLastLogPerNodeAsync(TaskId, It.IsAny<IReadOnlyCollection<long>>(), ServerTaskLogCategory.Error, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _activities.Setup(a => a.GetTreeByTaskIdAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync([new ActivityLog { Id = 1, NodeType = DeploymentActivityLogNodeType.Step, Name = "Step 1: Build", SortOrder = 1, Status = DeploymentActivityLogNodeStatus.Running }]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChange_EndsTheWaitAtOnce_AndAQuietTaskIsReadOnce(bool untilDone)
    {
        var wait = WaitAsync(untilDone);

        await Task.Delay(300);
        _reads.ShouldBe(1, "nobody said that anything changed");

        _state = "Success";
        _live.Changed(Topic);

        (await wait.WaitAsync(Soon)).State.ShouldBe("Success");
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
    public async Task ABusyLog_DoesNotMakeAWaitForTheEndReadMoreOftenThanTheGap()
    {
        var wait = WaitAsync(untilDone: true, gap: 300);

        for (var i = 0; i < 50; i++)
        {
            _live.Changed(Topic);
            await Task.Delay(20);
        }

        _reads.ShouldBeInRange(2, 8);

        _state = "Success";
        _live.Changed(Topic);
        await wait.WaitAsync(Soon);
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

        await ToldAsync(1);
        _live.Changed(Topic);
        await Task.Delay(100);
        _line = "Linking\u202e\u001b[31m " + new string('x', 5000);
        _live.Changed(Topic);
        await ToldAsync(2);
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
    public async Task WhenNobodyHearsIt_NothingIsReadForProgress()
    {
        var wait = WaitAsync(untilDone: true);

        await Task.Delay(100);
        _live.Changed(Topic);
        await Task.Delay(100);

        _activities.Verify(a => a.GetTreeByTaskIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _logs.Verify(l => l.GetLatestLogsByTaskAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

        _state = "Success";
        _live.Changed(Topic);
        await wait.WaitAsync(Soon);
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

        await Task.Delay(100);
        _line = "Linking";
        _live.Changed(Topic);
        await Task.Delay(100);
        _state = "Success";
        _live.Changed(Topic);

        (await wait.WaitAsync(Soon)).State.ShouldBe("Success");
        heard.ShouldBe(1);
    }

    private async Task ToldAsync(int count)
    {
        for (var i = 0; i < 100; i++)
        {
            lock (_told) if (_told.Count >= count) return;

            await Task.Delay(50);
        }

        throw new InvalidOperationException($"only {_told.Count} of {count} messages were told within 5 s");
    }

    // Nobody speaking up for a minute shows that it was the change, and not the next read of its own, that ended a wait.
    private Task<ServerTaskProgressUpdateDto> WaitAsync(bool untilDone, int gap = 1)
        => new ServerTaskProgressWaiter(_tasks.Object, _logs.Object, _activities.Object, new ServerTaskStepReader(_logs.Object), new ServerTaskProgressWaitSetting { UntilDoneReadGapMilliseconds = gap }, new McpSetting(), _live, new LiveEventSetting { FallbackReadMilliseconds = 60_000, MinReadGapMilliseconds = 1 }, _progress)
            .WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, UntilDone = untilDone, WaitSeconds = 20 });
}
