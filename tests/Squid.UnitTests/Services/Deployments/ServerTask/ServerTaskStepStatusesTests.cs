using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.AiAgents;
using Squid.Core.Settings.Mcp;
using Squid.Core.Settings.LiveEvents;
using Squid.Core.Settings.ServerTask;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.UnitTests.Services.LiveEvents;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.UnitTests.Services.Deployments.ServerTask;

/// <summary>
/// A task's steps read from its activity tree: one per step node in process order, the targets named by the nodes the run wrote for its actions,
/// the last error under a failed step only, bounded names and error, and a wait answer that keeps its lines whole by leaving out the earliest steps.
/// </summary>
public class ServerTaskStepStatusesTests
{
    private const int TaskId = 9;
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

    private static ActivityLog Node(long id, DeploymentActivityLogNodeType type, string name, int sortOrder, DeploymentActivityLogNodeStatus status, long? parentId = null, int startedSecond = 0) => new() { Id = id, ServerTaskId = TaskId, ParentId = parentId, NodeType = type, Name = name, SortOrder = sortOrder, Status = status, StartedAt = T0.AddSeconds(startedSecond), EndedAt = status is DeploymentActivityLogNodeStatus.Running ? null : T0.AddSeconds(startedSecond + 5) };

    private static ServerTaskLog Error(long nodeId, long sequence, string text) => new() { ServerTaskId = TaskId, ActivityNodeId = nodeId, SequenceNumber = sequence, Category = ServerTaskLogCategory.Error, MessageText = text };

    [Fact]
    public void Steps_InProcessOrder_WithTheirTargets_Times_AndTheLastErrorOfAFailedStep()
    {
        var nodes = new List<ActivityLog>
        {
            Node(1, DeploymentActivityLogNodeType.Task, "Deploy", 0, DeploymentActivityLogNodeStatus.Running),
            Node(3, DeploymentActivityLogNodeType.Step, "Step 2: Migrate", 2, DeploymentActivityLogNodeStatus.Failed, 1, 10),
            Node(2, DeploymentActivityLogNodeType.Step, "Step 1: Ship", 1, DeploymentActivityLogNodeStatus.Success, 1),
            Node(4, DeploymentActivityLogNodeType.Action, ActivityNodeNames.ForAction("web-1"), 1, DeploymentActivityLogNodeStatus.Success, 2, 1),
            Node(5, DeploymentActivityLogNodeType.Action, ActivityNodeNames.ForAction("web-2"), 1, DeploymentActivityLogNodeStatus.Success, 2, 2),
            Node(6, DeploymentActivityLogNodeType.Action, ActivityNodeNames.ForAction("web-1"), 2, DeploymentActivityLogNodeStatus.Success, 2, 3),
            Node(7, DeploymentActivityLogNodeType.Action, ActivityNodeNames.ForAction("db-1"), 1, DeploymentActivityLogNodeStatus.Failed, 3, 11)
        };

        var steps = ServerTaskStepStatuses.Of(nodes, [Error(7, 40, "exit code 1"), Error(3, 41, "Step failed on db-1")]);

        steps.Select(s => (s.Index, s.Name, s.Status)).ShouldBe([(1, "Step 1: Ship", DeploymentActivityLogNodeStatus.Success), (2, "Step 2: Migrate", DeploymentActivityLogNodeStatus.Failed)]);
        steps[0].Targets.ShouldBe(["web-1", "web-2"], "two actions on web-1 are one target");
        steps[0].TargetCount.ShouldBe(2);
        (steps[0].StartedAt, steps[0].EndedAt).ShouldBe((T0, T0.AddSeconds(5)));
        steps[0].Error.ShouldBeNull();
        steps[1].Targets.ShouldBe(["db-1"]);
        steps[1].Error.ShouldBe("Step failed on db-1", "the error logged last, by the step or a target");
        ServerTaskStepStatuses.ErrorSources(nodes).ShouldBe([3L, 7L], ignoreOrder: true);
    }

    [Fact]
    public void ARunOnServerStep_HasNoTargets_AndANotYetStartedStepIsNotListed()
    {
        var steps = ServerTaskStepStatuses.Of([Node(2, DeploymentActivityLogNodeType.Step, "Step 1: Script", 1, DeploymentActivityLogNodeStatus.Running), Node(3, DeploymentActivityLogNodeType.Action, ActivityNodeNames.ForAction(null), 1, DeploymentActivityLogNodeStatus.Running, 2)], []);

        steps.ShouldHaveSingleItem().Targets.ShouldBeEmpty();
        steps[0].EndedAt.ShouldBeNull();
    }

    [Fact]
    public void TargetNames_AndTheError_AreBounded()
    {
        var nodes = new List<ActivityLog> { Node(1, DeploymentActivityLogNodeType.Step, "Step 1: Fan out", 1, DeploymentActivityLogNodeStatus.Failed) };
        nodes.AddRange(Enumerable.Range(0, 25).Select(i => Node(100 + i, DeploymentActivityLogNodeType.Action, ActivityNodeNames.ForAction($"m-{i}"), 1, DeploymentActivityLogNodeStatus.Success, 1, i)));

        var step = ServerTaskStepStatuses.Of(nodes, [Error(1, 1, new string('x', 1000))]).Single();

        step.Targets.Count.ShouldBe(ServerTaskStepStatusDto.MaxTargetNames);
        step.TargetCount.ShouldBe(25);
        step.Error.Length.ShouldBe(ServerTaskStepStatusDto.MaxErrorLength);
        step.Error.ShouldEndWith("…");
    }

    [Theory]
    [InlineData("web-1")]
    [InlineData("Executing on stage")]
    public void ActionNodeNames_RoundTrip(string machine)
    {
        ActivityNodeNames.TargetOf(ActivityNodeNames.ForAction(machine)).ShouldBe(machine);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AnActionWithoutATarget_NamesNone(string machine)
    {
        ActivityNodeNames.TargetOf(ActivityNodeNames.ForAction(machine)).ShouldBeNull();
        ActivityNodeNames.TargetOf("Imported action").ShouldBeNull();
    }

    [Fact]
    public void StepsOverTheBudget_LeaveOutTheEarliest_AndSaySo()
    {
        var steps = Enumerable.Range(1, 50).Select(i => new ServerTaskStepStatusDto { Index = i, Name = $"Step {i}: {new string('n', 80)}" }).ToList();

        var (kept, omitted) = ServerTaskProgressWaiter.StepsWithinBudget(steps, 2_000);

        (kept.Count + omitted).ShouldBe(50);
        omitted.ShouldBeGreaterThan(0);
        kept[^1].Index.ShouldBe(50, "the latest steps are kept");
        System.Text.Json.JsonSerializer.Serialize(kept).Length.ShouldBeLessThanOrEqualTo(2_000);
        ServerTaskProgressWaiter.StepsWithinBudget(steps, 1_000_000).Omitted.ShouldBe(0);
    }

    [Fact]
    public async Task TheWait_AnswersEveryStartedStep_ReadingErrorsOnlyForFailedSteps()
    {
        var tasks = new Mock<IServerTaskDataProvider>();
        var logs = new Mock<IServerTaskLogDataProvider>();
        var activities = new Mock<IActivityLogDataProvider>();

        tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskEntity { Id = TaskId, State = "Executing" });
        logs.Setup(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([new ServerTaskLog { ServerTaskId = TaskId, SequenceNumber = 1, MessageText = "hi" }]);
        logs.Setup(l => l.GetLastLogPerNodeAsync(TaskId, It.IsAny<IReadOnlyCollection<long>>(), ServerTaskLogCategory.Error, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        activities.Setup(a => a.GetTreeByTaskIdAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync([Node(2, DeploymentActivityLogNodeType.Step, "Step 1: Ship", 1, DeploymentActivityLogNodeStatus.Running), Node(3, DeploymentActivityLogNodeType.Action, ActivityNodeNames.ForAction("web-1"), 1, DeploymentActivityLogNodeStatus.Running, 2)]);

        var update = await new ServerTaskProgressWaiter(tasks.Object, logs.Object, activities.Object, new ServerTaskStepReader(logs.Object), new ServerTaskProgressWaitSetting(), new McpSetting(), TaskPulseFakes.PulsesOver(tasks.Object, logs.Object, activities.Object), new LiveSignal(new FakeLiveRelay()), new LiveEventSetting { FallbackReadMilliseconds = 50, MinReadGapMilliseconds = 1 }, new CallProgress()).WaitAsync(new WaitServerTaskProgressRequest { TaskId = TaskId, WaitSeconds = 1 });

        update.Steps.ShouldHaveSingleItem().Targets.ShouldBe(["web-1"]);
        update.EarlierStepsOmitted.ShouldBe(0);
        update.NewLines.ShouldHaveSingleItem();
        logs.Verify(l => l.GetLastLogPerNodeAsync(TaskId, It.Is<IReadOnlyCollection<long>>(ids => ids.Count == 0), ServerTaskLogCategory.Error, It.IsAny<CancellationToken>()), Times.Once);
    }
}
