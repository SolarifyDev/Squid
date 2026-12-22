using System.Data;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Lifecycle.Handlers;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.ServerTask;

namespace Squid.IntegrationTests.Deployments.ServerTasks;

/// <summary>
/// The task progress wait on real Postgres, with the writes made from another scope (another DbContext, as another pod would): lines appended
/// mid-wait and a state changed mid-wait end it at the next poll, a quiet task ends it at the timeout, a finished task answers at once, and the
/// waiting scope's connection is closed while it sleeps. Permission and space rules are in <c>CrossSpaceAuthorizationIntegrationTests</c>.
/// </summary>
public class IntegrationServerTaskProgressWait : ServerTaskFixtureBase
{
    [Fact]
    public async Task LinesAppendedMidWait_AreReturnedPromptly()
    {
        var taskId = await CreateTaskAsync("Executing");
        await AppendLinesAsync(taskId, 1, 2);

        var (update, elapsed) = await WaitWhileAsync(new WaitServerTaskProgressRequest { TaskId = taskId, AfterSequenceNumber = 2, WaitSeconds = 20 }, () => AppendLinesAsync(taskId, 3, 4));

        update.NewLines.Select(l => (l.SequenceNumber, l.MessageText)).ShouldBe([(3L, "line 3"), (4L, "line 4")]);
        update.NextSequenceNumber.ShouldBe(4);
        update.IsCompleted.ShouldBeFalse();
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(4), "lines written at 0.5s answer at the next 1s poll, not at the 20s timeout");
    }

    [Fact]
    public async Task AStateChangedMidWait_IsReturned()
    {
        var taskId = await CreateTaskAsync("Executing");

        var (update, elapsed) = await WaitWhileAsync(new WaitServerTaskProgressRequest { TaskId = taskId, WaitSeconds = 20 }, () => SetStateAsync(taskId, "Success"));

        update.State.ShouldBe("Success");
        update.IsCompleted.ShouldBeTrue();
        update.Progress.ProgressPercentage.ShouldBe(100);
        update.NewLines.ShouldBeEmpty();
        update.NextSequenceNumber.ShouldBeNull("no lines and no cursor");
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task NoNewLines_ReturnsAtTheTimeout_WithTheCurrentStep()
    {
        var taskId = await CreateTaskAsync("Executing");
        await AppendLinesAsync(taskId, 1);
        await AddStepAsync(taskId, "Step 1: Ship", 1);

        var (update, elapsed) = await WaitWhileAsync(new WaitServerTaskProgressRequest { TaskId = taskId, AfterSequenceNumber = 1, WaitSeconds = 2 }, () => Task.CompletedTask);

        update.NewLines.ShouldBeEmpty();
        update.NextSequenceNumber.ShouldBe(1);
        (update.CurrentStep.Name, update.CurrentStep.Index).ShouldBe(("Step 1: Ship", 1));
        elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(1900));
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task AFinishedTask_AnswersAtOnce_AndMissingTaskIsNull()
    {
        var taskId = await CreateTaskAsync("Failed");

        var (update, elapsed) = await WaitWhileAsync(new WaitServerTaskProgressRequest { TaskId = taskId, WaitSeconds = 20 }, () => Task.CompletedTask);
        var missing = await Run<IServerTaskProgressWaiter, ServerTaskProgressUpdateDto>(w => w.WaitAsync(new WaitServerTaskProgressRequest { TaskId = 987_654_321, WaitSeconds = 20 }));

        (update.State, update.IsCompleted).ShouldBe(("Failed", true));
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
        missing.ShouldBeNull();
    }

    // The wait shares its scope's DbContext; between polls that context's connection must be back in the pool, not held for up to 25 seconds.
    [Fact]
    public async Task WhileItSleeps_TheWaitingScopeHoldsNoConnection()
    {
        var taskId = await CreateTaskAsync("Executing");
        var states = new List<ConnectionState>();

        await Run<IServerTaskProgressWaiter, SquidDbContext>(async (waiter, db) =>
        {
            var wait = waiter.WaitAsync(new WaitServerTaskProgressRequest { TaskId = taskId, WaitSeconds = 3 });

            foreach (var at in new[] { 400, 1000 })
            {
                await Task.Delay(at);
                states.Add(db.Database.GetDbConnection().State);
            }

            await wait;
        });

        states.ShouldAllBe(s => s == ConnectionState.Closed);
    }

    // A resumed run starts a new context; its lines continue after the paused run's, so a reader holding the paused run's cursor gets them.
    [Fact]
    public async Task AResumedRun_NumbersAfterThePausedRun_AndTheWaitReturnsItsLines()
    {
        var taskId = await CreateTaskAsync("Executing");

        await WithWriterAsync(async writer =>
        {
            var paused = RunLogger(writer, taskId);

            await LogTargetsAsync(paused, "first-run-a", "first-run-b");
            await paused.HandleAsync(new DeploymentCompletingEvent(new DeploymentPausedEvent(new DeploymentEventContext { PauseReason = "a test pause" })), CancellationToken.None);
        });
        await SetStateAsync(taskId, "Paused");

        var cursor = (await SequenceNumbersAsync(taskId)).Max();
        await SetStateAsync(taskId, "Executing");

        var (update, _) = await WaitWhileAsync(new WaitServerTaskProgressRequest { TaskId = taskId, AfterSequenceNumber = cursor, WaitSeconds = 20 }, () => WithWriterAsync(async writer =>
        {
            await LogTargetsAsync(RunLogger(writer, taskId), "resumed-a", "resumed-b");
            await writer.FlushAsync();
        }));

        cursor.ShouldBe(3, "two lines and the pause line");
        update.NewLines.Select(l => l.SequenceNumber).ShouldBe([4L, 5L]);
        update.NewLines.Select(l => l.MessageText.Split(" (")[0]).ShouldBe(["Preparing target: resumed-a", "Preparing target: resumed-b"]);
        (await SequenceNumbersAsync(taskId)).ShouldBe([1L, 2L, 3L, 4L, 5L]);
    }

    // The runner writes the outcome's state only after DeploymentCompletingEvent returns: by then every buffered line is committed, after a provisional line.
    [Fact]
    public async Task Completing_CommitsEveryBufferedLine_BeforeItReturns()
    {
        var taskId = await CreateTaskAsync("Executing");

        await WithWriterAsync(async writer =>
        {
            var logger = RunLogger(writer, taskId);

            await LogTargetsAsync(logger, "buffered");
            await logger.HandleAsync(new DeploymentCompletingEvent(new DeploymentSucceededEvent(new DeploymentEventContext())), CancellationToken.None);
        });

        (await MessagesAsync(taskId)).Select(m => m.Split(" (")[0]).ShouldBe(["Preparing target: buffered", "Recording the deployment outcome: Success"]);
    }

    // The production writer over this class's database (the container's DbContextOptions name the shared base database, not the isolated one).
    private async Task WithWriterAsync(Func<IDeploymentLogWriter, Task> use)
    {
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        await using var writer = new DeploymentLogWriter(new DbContextOptionsBuilder<SquidDbContext>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention().Options);

        await use(writer);
    }

    // The definitive outcome line is written just after the state write, then the task node is marked: a wait that sees the task finished first
    // keeps reading until the node is marked, so its answer carries the definitive line.
    [Fact]
    public async Task AWaitThatSeesTheTaskFinishedFirst_WaitsForTheDefinitiveOutcomeLine()
    {
        var taskId = await CreateTaskAsync("Success");
        var node = await Run<IServerTaskService, ActivityLog>(tasks => tasks.AddActivityNodeAsync(taskId, null, "Deploy", DeploymentActivityLogNodeType.Task, DeploymentActivityLogNodeStatus.Running, 0));
        await AppendLinesAsync(taskId, 1);

        var (update, elapsed) = await WaitWhileAsync(new WaitServerTaskProgressRequest { TaskId = taskId, WaitSeconds = 20 }, async () =>
        {
            await AppendLinesAsync(taskId, 2);
            await Run<IServerTaskService>(tasks => tasks.UpdateActivityNodeStatusAsync(node.Id, DeploymentActivityLogNodeStatus.Success, DateTimeOffset.UtcNow));
        });

        update.IsCompleted.ShouldBeTrue();
        update.NewLines.Select(l => l.SequenceNumber).ShouldBe([1L, 2L]);
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3));
    }

    private static DeploymentActivityLogger RunLogger(IDeploymentLogWriter writer, int taskId)
    {
        var logger = new DeploymentActivityLogger(writer);

        logger.Initialize(new DeploymentTaskContext { ServerTaskId = taskId });

        return logger;
    }

    private static async Task LogTargetsAsync(DeploymentActivityLogger logger, params string[] machines)
    {
        foreach (var machine in machines) await logger.HandleAsync(new TargetPreparingEvent(new DeploymentEventContext { MachineName = machine }), CancellationToken.None);
    }

    private Task<List<long>> SequenceNumbersAsync(int taskId) => Run<IServerTaskLogDataProvider, List<long>>(async logs => (await logs.GetLogsByTaskIdAsync(taskId)).Select(l => l.SequenceNumber).ToList());

    private Task<List<string>> MessagesAsync(int taskId) => Run<IServerTaskLogDataProvider, List<string>>(async logs => (await logs.GetLogsByTaskIdAsync(taskId)).Select(l => l.MessageText).ToList());

    private async Task<(ServerTaskProgressUpdateDto Update, TimeSpan Elapsed)> WaitWhileAsync(WaitServerTaskProgressRequest request, Func<Task> midWait)
    {
        var clock = Stopwatch.StartNew();
        var wait = Run<IServerTaskProgressWaiter, ServerTaskProgressUpdateDto>(w => w.WaitAsync(request));

        await Task.Delay(500);
        await midWait();

        var update = await wait;

        return (update, clock.Elapsed);
    }

    // The steps as the run writes them (a step node, an action node per target, an error line under a failed target), read by the wait and the task
    // read alike: on real Postgres the "last error per node" query runs as one grouped query and picks the latest line of each node.
    [Fact]
    public async Task TheWaitAndTheTaskRead_ReportEachStep_WithItsTargets_AndTheLastErrorOfAFailedOne()
    {
        var taskId = await CreateTaskAsync("Executing");

        await Run<IServerTaskService>(async tasks =>
        {
            var ship = await tasks.AddActivityNodeAsync(taskId, null, "Step 1: Ship", DeploymentActivityLogNodeType.Step, DeploymentActivityLogNodeStatus.Running, 1);
            var web = await tasks.AddActivityNodeAsync(taskId, ship.Id, ActivityNodeNames.ForAction("web-1"), DeploymentActivityLogNodeType.Action, DeploymentActivityLogNodeStatus.Running, 1);
            var db = await tasks.AddActivityNodeAsync(taskId, ship.Id, ActivityNodeNames.ForAction("db-1"), DeploymentActivityLogNodeType.Action, DeploymentActivityLogNodeStatus.Running, 2);

            await tasks.AddLogAsync(taskId, 1, ServerTaskLogCategory.Error, "first error on db-1", "db-1", db.Id);
            await tasks.AddLogAsync(taskId, 2, ServerTaskLogCategory.Info, "a later info line", "db-1", db.Id);
            await tasks.AddLogAsync(taskId, 3, ServerTaskLogCategory.Error, "exit code 3 on db-1", "db-1", db.Id);
            await tasks.AddLogAsync(taskId, 4, ServerTaskLogCategory.Error, "an earlier failure on web-1", "web-1", web.Id);
            await tasks.UpdateActivityNodeStatusAsync(db.Id, DeploymentActivityLogNodeStatus.Failed, DateTimeOffset.UtcNow);
            await tasks.UpdateActivityNodeStatusAsync(ship.Id, DeploymentActivityLogNodeStatus.Failed, DateTimeOffset.UtcNow);
            await tasks.AddActivityNodeAsync(taskId, null, "Step 2: Smoke", DeploymentActivityLogNodeType.Step, DeploymentActivityLogNodeStatus.Running, 2);
        });

        var (update, _) = await WaitWhileAsync(new WaitServerTaskProgressRequest { TaskId = taskId, WaitSeconds = 1 }, () => Task.CompletedTask);
        var read = await Run<IServerTaskService, ServerTaskSummaryDto>(tasks => tasks.GetTaskWithStepsAsync(taskId));

        update.Steps.Select(s => (s.Index, s.Name, s.Status)).ShouldBe([(1, "Step 1: Ship", DeploymentActivityLogNodeStatus.Failed), (2, "Step 2: Smoke", DeploymentActivityLogNodeStatus.Running)]);
        update.Steps[0].Targets.ShouldBe(["web-1", "db-1"]);
        update.Steps[0].Error.ShouldBe("an earlier failure on web-1", "the error logged last under the step, by sequence");
        update.Steps[0].EndedAt.ShouldNotBeNull();
        update.Steps[1].Error.ShouldBeNull();
        read.Steps.Select(s => (s.Index, s.Error)).ShouldBe(update.Steps.Select(s => (s.Index, s.Error)));
    }

    [Fact]
    public async Task ATaskWithoutSteps_ReadsAsItAlwaysDid()
    {
        var taskId = await CreateTaskAsync("Pending");

        (await Run<IServerTaskService, ServerTaskSummaryDto>(tasks => tasks.GetTaskWithStepsAsync(taskId))).Steps.ShouldBeNull("absent from the JSON, so the legacy task read is unchanged");
        (await Run<IServerTaskService, ServerTaskSummaryDto>(tasks => tasks.GetTaskWithStepsAsync(987_654_321))).ShouldBeNull();
    }

    private async Task<int> CreateTaskAsync(string state)
    {
        var taskId = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => taskId = (await new TestDataBuilder(repository, unitOfWork).CreateServerTaskAsync(state)).Id);

        return taskId;
    }

    private Task AppendLinesAsync(int taskId, params long[] sequenceNumbers) => Run<IServerTaskLogDataProvider>(logs => logs.AddLogsAsync(sequenceNumbers.Select(n => new ServerTaskLog { ServerTaskId = taskId, SequenceNumber = n, Category = ServerTaskLogCategory.Info, MessageText = $"line {n}", Source = "it", OccurredAt = DateTimeOffset.UtcNow }).ToList()));

    private Task SetStateAsync(int taskId, string state) => Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync("UPDATE server_task SET state = {0} WHERE id = {1}", state, taskId));

    private Task AddStepAsync(int taskId, string name, int sortOrder) => Run<IServerTaskService>(tasks => tasks.AddActivityNodeAsync(taskId, null, name, DeploymentActivityLogNodeType.Step, DeploymentActivityLogNodeStatus.Running, sortOrder));
}
