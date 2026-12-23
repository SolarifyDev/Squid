using System.Diagnostics;
using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Enums.Deployments;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.UnitTests.Services.Deployments.ServerTask;

/// <summary>What the database is asked for those who wait for one task does not grow with how many they are. The reads are held open by the test, so how fast the machine is does not matter.</summary>
public class ServerTaskPulsesTests
{
    private const int TaskId = 42;

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

    private readonly Mock<IServerTaskDataProvider> _tasks = new();
    private readonly Mock<IServerTaskLogDataProvider> _logs = new();
    private readonly Mock<IActivityLogDataProvider> _activities = new();
    private readonly SemaphoreSlim _mayRead = new(0);
    private readonly SemaphoreSlim _began = new(0);
    private readonly List<long> _begins = [];

    public ServerTaskPulsesTests()
    {
        _tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(async (int id, CancellationToken _) =>
        {
            int number;
            lock (_begins)
            {
                _begins.Add(Stopwatch.GetTimestamp());
                number = _begins.Count;
            }

            _began.Release();
            await _mayRead.WaitAsync(Soon);

            return new ServerTaskEntity { Id = id, State = $"read {number}" };
        });
        _logs.Setup(l => l.GetLatestLogsByTaskAsync(It.IsAny<int>(), 1, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _activities.Setup(a => a.GetRunningNodesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
    }

    [Fact]
    public async Task HoweverManyAsk_WhileOneReadRuns_TheyShareTheNext()
    {
        var pulses = Pulses();
        var first = pulses.ReadAsync(TaskId, CancellationToken.None);
        await BeganAsync();

        var others = Enumerable.Range(0, 200).Select(_ => pulses.ReadAsync(TaskId, CancellationToken.None)).ToList();
        _mayRead.Release(100);

        (await first.WaitAsync(Soon)).Task.State.ShouldBe("read 1");
        (await Task.WhenAll(others).WaitAsync(Soon)).ShouldAllBe(p => p.Task.State == "read 2", "the running read may have passed what they were woken for; one more serves all");
        _begins.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ReadsOfOneTask_BeginNoSoonerThanTheGapAfterOneAnother_WhoeverAsks()
    {
        var pulses = Pulses(gap: 100);
        _mayRead.Release(100);
        var asked = Stopwatch.GetTimestamp();

        for (var i = 0; i < 4; i++) await pulses.ReadAsync(TaskId, CancellationToken.None).WaitAsync(Soon);

        Stopwatch.GetElapsedTime(asked, _begins[^1]).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(295), "three gaps before the fourth read");
    }

    [Fact]
    public async Task OneTask_DoesNotHoldUpAnother()
    {
        var pulses = Pulses(gap: 60_000);
        _mayRead.Release(100);

        await pulses.ReadAsync(TaskId, CancellationToken.None).WaitAsync(Soon);
        (await pulses.ReadAsync(TaskId + 1, CancellationToken.None).WaitAsync(Soon)).Task.Id.ShouldBe(TaskId + 1);
    }

    [Fact]
    public async Task OneWhoLeaves_LeavesTheReadToTheOthers()
    {
        var pulses = Pulses();
        using var leaving = new CancellationTokenSource();
        var leaver = pulses.ReadAsync(TaskId, leaving.Token);
        var other = pulses.ReadAsync(TaskId, CancellationToken.None);

        leaving.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => leaver.WaitAsync(Soon));
        _mayRead.Release(100);

        (await other.WaitAsync(Soon)).ShouldNotBeNull();
    }

    [Fact]
    public async Task AFailedRead_FailsThoseWhoAsked_AndTheNextReadWorks()
    {
        var pulses = Pulses();
        _mayRead.Release(100);
        _logs.SetupSequence(l => l.GetLatestLogsByTaskAsync(TaskId, 1, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("the database went away")).ReturnsAsync([]);

        (await Should.ThrowAsync<InvalidOperationException>(() => pulses.ReadAsync(TaskId, CancellationToken.None).WaitAsync(Soon))).Message.ShouldBe("the database went away");
        (await pulses.ReadAsync(TaskId, CancellationToken.None).WaitAsync(Soon)).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("Success", DeploymentActivityLogNodeType.Task, true)]
    [InlineData("Success", DeploymentActivityLogNodeType.Step, false)]
    [InlineData("Executing", DeploymentActivityLogNodeType.Task, false)]
    public void TheOutcomeIsPending_WhileTheNodeOfAFinishedTaskStillRuns(string state, DeploymentActivityLogNodeType running, bool expected)
        => new ServerTaskPulse(new ServerTaskEntity { State = state }, null, [Node(running, "a", 1)]).IsOutcomePending.ShouldBe(expected);

    [Fact]
    public void TheCurrentStep_IsTheLastOfThoseThatRun()
    {
        var task = new ServerTaskEntity { State = "Executing" };

        new ServerTaskPulse(task, null, [Node(DeploymentActivityLogNodeType.Task, "Deploy", 9), Node(DeploymentActivityLogNodeType.Step, "b", 2), Node(DeploymentActivityLogNodeType.Step, "a", 1)]).CurrentStep.ShouldBe("b");
        new ServerTaskPulse(task, null, []).CurrentStep.ShouldBeNull();
    }

    private static ActivityLog Node(DeploymentActivityLogNodeType type, string name, int order) => new() { NodeType = type, Name = name, SortOrder = order, Status = DeploymentActivityLogNodeStatus.Running };

    private ServerTaskPulses Pulses(int gap = 1) => TaskPulseFakes.PulsesOver(_tasks.Object, _logs.Object, _activities.Object, gap);

    private async Task BeganAsync() => (await _began.WaitAsync(Soon)).ShouldBeTrue("the read did not begin");
}
