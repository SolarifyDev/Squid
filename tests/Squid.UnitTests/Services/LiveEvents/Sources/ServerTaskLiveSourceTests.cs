using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.LiveEvents.Sources.ServerTasks;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Settings.ServerTask;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Models.Publishing;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.UnitTests.Services.LiveEvents.Sources;

/// <summary>A server task as a source of live events: what each part of a reading holds, and when the task is over.</summary>
public class ServerTaskLiveSourceTests
{
    private const int TaskId = 42;

    private readonly Mock<IServerTaskDataProvider> _tasks = new();
    private readonly Mock<IServerTaskLogDataProvider> _logs = new();
    private readonly Mock<IActivityLogDataProvider> _nodes = new();
    private readonly Mock<IRepository> _repository = new();
    private readonly List<DeploymentInterruption> _interruptions = [];
    private readonly List<ActivityLog> _tree = [];
    private readonly ServerTaskEntity _task = new() { Id = TaskId, Name = "Deploy", State = TaskState.Executing };

    public ServerTaskLiveSourceTests()
    {
        _tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync(_task);
        _nodes.Setup(n => n.GetTreeByTaskIdAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync(() => _tree.ToList());
        _logs.Setup(l => l.GetLatestLogsByTaskAsync(TaskId, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _logs.Setup(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<DeploymentInterruption, bool>>>())).Returns((Expression<Func<DeploymentInterruption, bool>> p) => _interruptions.AsQueryable().Where(p).BuildMock());
    }

    [Fact]
    public async Task ATaskThatDoesNotExist_IsNoReading()
        => (await Source().ReadAsync("7", null, 10, CancellationToken.None)).ShouldBeNull();

    [Fact]
    public async Task TheState_IsTheTaskAsItsOwnReadAnswersIt()
    {
        _task.HasPendingInterruptions = true;
        _task.ErrorMessage = "no such image";

        var reading = await ReadAsync();

        JsonSerializer.Serialize(reading.State).ShouldBe(JsonSerializer.Serialize(ServerTaskService.MapTask(_task)));
    }

    [Theory]
    [InlineData(null, 7)]
    [InlineData(12L, 7)]
    public async Task Lines_AreTheLastOnes_OrThoseAfterTheCursor(long? after, int take)
    {
        _logs.Setup(l => l.GetLatestLogsByTaskAsync(TaskId, take, It.IsAny<CancellationToken>())).ReturnsAsync([Line(1, 5)]);
        _logs.Setup(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, 12, take, It.IsAny<CancellationToken>())).ReturnsAsync([Line(2, 13, node: 9)]);

        var reading = await Source().ReadAsync("42", after, take, CancellationToken.None);

        var line = reading.Lines.ShouldHaveSingleItem();
        var dto = line.Value.ShouldBeOfType<ServerTaskLiveLineDto>();
        (line.Id, line.Sequence).ShouldBe(after == null ? (1L, 5L) : (2L, 13L));
        (dto.Id, dto.SequenceNumber, dto.ActivityNodeId).ShouldBe(after == null ? (1L, 5L, (long?)null) : (2L, 13L, 9L));
        (dto.MessageText, dto.Detail, dto.Source, dto.Category).ShouldBe(("a line", "its detail", "web-1", ServerTaskLogCategory.Error));
    }

    [Fact]
    public async Task Steps_AreFlat_WithTheirParent()
    {
        _tree.Add(Node(1, null, DeploymentActivityLogNodeType.Task, DeploymentActivityLogNodeStatus.Running));
        _tree.Add(Node(2, 1, DeploymentActivityLogNodeType.Step, DeploymentActivityLogNodeStatus.Success));

        var steps = ItemsOf<ServerTaskLiveStepDto>(await ReadAsync(), "steps");

        steps.Select(s => (s.Key, s.Value.ParentId, s.Value.Status, s.Value.Name)).ShouldBe([(1, null, DeploymentActivityLogNodeStatus.Running, "node 1"), (2, 1, DeploymentActivityLogNodeStatus.Success, "node 2")]);
    }

    [Fact]
    public async Task Interruptions_SayWhetherTheyArePending_AndNothingOfWhatTheyAsk()
    {
        var changed = DateTimeOffset.UtcNow;
        _interruptions.Add(new DeploymentInterruption { Id = 3, ServerTaskId = TaskId, StepName = "Approve", FormJson = "{}", LastModifiedDate = changed });
        _interruptions.Add(new DeploymentInterruption { Id = 4, ServerTaskId = TaskId, Resolution = "Proceed", LastModifiedDate = changed });
        _interruptions.Add(new DeploymentInterruption { Id = 5, ServerTaskId = TaskId + 1 });

        var interruptions = ItemsOf<ServerTaskLiveInterruptionDto>(await ReadAsync(), "interruptions");

        interruptions.Select(i => (i.Key, i.Value.IsPending, i.Value.LastModifiedDate)).ShouldBe([(3, true, changed), (4, false, changed)]);
        typeof(ServerTaskLiveInterruptionDto).GetProperties().Select(p => p.Name).ShouldBe(["Id", "IsPending", "LastModifiedDate"], ignoreOrder: true, customMessage: "a task's stream needs TaskView only; what an interruption asks needs InterruptionView");
    }

    [Fact]
    public async Task Outputs_AreWhatTheScriptsReported_PerTarget()
    {
        _task.JSON = PublishOutcomeJson.With(PublishOutcomeJson.With(null, new PublishOutcome { MachineId = 8, Port = 3000, Host = "10.0.0.8" }), new PublishOutcome { MachineId = 9, Part = "web", FailureCode = PublishFailureCodes.PortTaken, FailureDetail = "3000" });

        var outputs = ItemsOf<ServerTaskLiveOutputDto>(await ReadAsync(), "outputs");

        outputs.Select(o => (o.Key, o.Value.Port, o.Value.Host, o.Value.FailureCode, o.Value.FailureDetail)).ShouldBe([(8, 3000, "10.0.0.8", null, null), (9, null, null, PublishFailureCodes.PortTaken, "3000")]);
        outputs.Select(o => o.Value.Part).ShouldBe([null, "web"]);
    }

    [Theory]
    [InlineData(TaskState.Executing, DeploymentActivityLogNodeStatus.Running, 0, false)]
    [InlineData(TaskState.Paused, DeploymentActivityLogNodeStatus.Running, 0, false)]
    [InlineData(TaskState.Success, DeploymentActivityLogNodeStatus.Running, 0, false)]     // its last line is written after its state
    [InlineData(TaskState.Success, DeploymentActivityLogNodeStatus.Success, 0, true)]
    [InlineData(TaskState.Failed, DeploymentActivityLogNodeStatus.Running, 60, true)]      // its server died: nobody will mark the node
    [InlineData(TaskState.Cancelled, null, 0, true)]                                       // cancelled before it began: no nodes
    public async Task ATaskIsOver_OnceItsLastLineIsWritten(string state, DeploymentActivityLogNodeStatus? root, int secondsAgo, bool finished)
    {
        _task.State = state;
        _task.CompletedTime = TaskState.IsTerminal(state) ? DateTimeOffset.UtcNow.AddSeconds(-secondsAgo) : null;
        if (root != null) _tree.Add(Node(1, null, DeploymentActivityLogNodeType.Task, root.Value));

        (await ReadAsync()).Finished.ShouldBe(finished);
    }

    [Fact]
    public async Task TheTaskIsReadFirst_AndItsLinesLast()
    {
        // So a reading that says the task is over has the lines written before its end.
        var order = new List<string>();
        _tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync(_task).Callback(() => order.Add("task"));
        _nodes.Setup(n => n.GetTreeByTaskIdAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync([]).Callback(() => order.Add("steps"));
        _logs.Setup(l => l.GetLogsByTaskIdAfterSequenceAsync(TaskId, 3, 10, It.IsAny<CancellationToken>())).ReturnsAsync([]).Callback(() => order.Add("lines"));

        await Source().ReadAsync("42", 3, 10, CancellationToken.None);

        order[0].ShouldBe("task");
        order[^1].ShouldBe("lines");
    }

    [Fact]
    public void NothingItSends_IsMarkedSecret()
    {
        // Answers to an AI agent are masked by these marks after the fact, field by field; a stream is shared by its readers, so it must have nothing to mask.
        var types = new[] { typeof(ServerTaskLiveUpdateDto), typeof(ServerTaskSummaryDto), typeof(ServerTaskLiveStepDto), typeof(ServerTaskLiveLineDto), typeof(ServerTaskLiveInterruptionDto), typeof(ServerTaskLiveOutputDto) };

        foreach (var property in types.SelectMany(type => type.GetProperties()))
            property.GetCustomAttributes(inherit: true).Select(a => a.GetType().Name).ShouldNotContain(name => name.StartsWith("Secret"), $"{property.DeclaringType!.Name}.{property.Name}");
    }

    private Task<LiveReading> ReadAsync() => Source().ReadAsync("42", null, 10, CancellationToken.None);

    private ServerTaskLiveSource Source() => new(_tasks.Object, _nodes.Object, _logs.Object, _repository.Object, new ServerTaskProgressWaitSetting());

    private static List<(long Key, T Value)> ItemsOf<T>(LiveReading reading, string part) => reading.Items.Where(i => i.Part == part).Select(i => (i.Id, i.Value.ShouldBeOfType<T>())).ToList();

    private static ServerTaskLog Line(long id, long sequence, long? node = null) => new() { Id = id, ServerTaskId = TaskId, SequenceNumber = sequence, ActivityNodeId = node, MessageText = "a line", Detail = "its detail", Source = "web-1", Category = ServerTaskLogCategory.Error };

    private static ActivityLog Node(long id, long? parent, DeploymentActivityLogNodeType type, DeploymentActivityLogNodeStatus status) => new() { Id = id, ServerTaskId = TaskId, ParentId = parent, NodeType = type, Status = status, Name = $"node {id}", SortOrder = (int)id };
}
