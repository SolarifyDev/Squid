using System.Text;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.LiveEvents.Relays;
using Squid.Core.Settings.Caching;
using Squid.Core.Settings.LiveEvents;
using Squid.Core.Settings.System;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Models.LiveEvents;
using Squid.Message.Requests.Deployments.ServerTask;

namespace Squid.IntegrationTests.Services.LiveEvents;

/// <summary>
/// Fidelity: HIGH. Real Postgres and the production container: a task followed through the hub while the production services write its progress. The fallback read is a minute away here, so a change is only seen in time
/// because whoever wrote it said so: each test fails when its write place stops signalling.
/// </summary>
public class IntegrationServerTaskLive : IntegrationTestBase<IntegrationServerTaskLive>, IDisposable
{
    private const string DatabaseName = "squid_it_live_task";

    private static readonly SqlCounter Sql = new();

    private readonly CancellationTokenSource _closing = new(TimeSpan.FromMinutes(1));

    public IntegrationServerTaskLive() : base("LiveTask", DatabaseName, Register)
    {
    }

    // Everything of the container writes to this class's own database: the log writer is a singleton over the container's options, which would name the shared one.
    private static void Register(ContainerBuilder builder)
    {
        builder.Register(c => new DbContextOptionsBuilder<SquidDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(c.Resolve<SquidConnectionString>().Value) { Database = TestDatabaseNames.ForProcess(DatabaseName), ConnectionIdleLifetime = 2, ConnectionPruningInterval = 1 }.ToString()).UseSnakeCaseNamingConvention().AddInterceptors(Sql).Options).As<DbContextOptions<SquidDbContext>>().SingleInstance();
        builder.Register(c => new SquidDbContext(c.Resolve<DbContextOptions<SquidDbContext>>())).AsSelf().As<DbContext>().AsImplementedInterfaces().InstancePerLifetimeScope();
        builder.RegisterInstance(new LiveEventSetting { FallbackReadMilliseconds = 60_000, RememberedLines = 100 });
    }

    [Fact]
    public async Task ARun_IsSeenAsItHappens_ToItsLastLine()
    {
        var taskId = await CreateTaskAsync(TaskState.Pending);
        var reader = Follow(taskId);
        await reader.UntilAsync(r => r.State == TaskState.Pending, "the waiting task");

        await Run<IServerTaskService>(tasks => tasks.StartExecutingAsync(taskId));
        await reader.UntilAsync(r => r.State == TaskState.Executing, "the start");

        await using var scope = CurrentScope.BeginLifetimeScope();
        var run = RunOf(scope, taskId);

        await run.EmitAsync(new DeploymentStartingEvent(new DeploymentEventContext()), CancellationToken.None);
        await run.EmitAsync(new StepStartingEvent(Step(1, "Ship")), CancellationToken.None);
        await run.EmitAsync(new ActionExecutingEvent(Step(1, "Ship")), CancellationToken.None);
        await run.EmitAsync(new ScriptProgressReceivedEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "web-1", ScriptOutputChunk = [new ScriptOutputLine("pulling", false)] }), CancellationToken.None);
        await reader.UntilAsync(r => r.Messages.Contains("pulling") && StatusOf(r, "Ship") == DeploymentActivityLogNodeStatus.Running, "the first step and what it prints");

        await run.EmitAsync(new ActionSucceededEvent(Step(1, "Ship")), CancellationToken.None);
        await run.EmitAsync(new StepCompletedEvent(Step(1, "Ship")), CancellationToken.None);
        await run.EmitAsync(new DeploymentCompletingEvent(new DeploymentSucceededEvent(new DeploymentEventContext())), CancellationToken.None);
        await Run<IServerTaskService>(tasks => tasks.TransitionStateAsync(taskId, TaskState.Executing, TaskState.Success));
        await run.EmitAsync(new DeploymentSucceededEvent(new DeploymentEventContext()), CancellationToken.None);

        await reader.UntilDoneAsync(TimeSpan.FromSeconds(5));
        reader.Events[^1].ShouldBe(LiveEventNames.Finished);
        reader.State.ShouldBe(TaskState.Success);
        reader.Messages[^1].ShouldBe("Deployment completed successfully", "the end is told after the task's last line");
        reader.Items("steps").Count.ShouldBe(3, "the deployment, its step and its action");
        reader.Items("steps").ShouldAllBe(s => s["status"]!.GetValue<int>() == (int)DeploymentActivityLogNodeStatus.Success);
        reader.Sequences.ShouldBe(await StoredSequencesAsync(taskId));
    }

    [Fact]
    public async Task AStepThatBegins_AndItsStatus_AreSeenWithoutALogLine()
    {
        var taskId = await CreateTaskAsync(TaskState.Executing);
        var reader = Follow(taskId);
        await using var scope = CurrentScope.BeginLifetimeScope();
        var run = RunOf(scope, taskId);
        await reader.UntilAsync(r => r.Events.Count > 0, "the snapshot");

        await run.EmitAsync(new StepStartingEvent(Step(1, "Ship")), CancellationToken.None);
        await reader.UntilAsync(r => StatusOf(r, "Ship") == DeploymentActivityLogNodeStatus.Running, "the step that began");
        await UntilQuietAsync(taskId);

        await run.EmitAsync(new StepCompletedEvent(new DeploymentEventContext { StepDisplayOrder = 1, StepName = "Ship", Failed = true }), CancellationToken.None);
        await reader.UntilAsync(r => StatusOf(r, "Ship") == DeploymentActivityLogNodeStatus.Failed, "the step that failed");

        reader.Lines.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnInterruption_IsSeenWhenItIsRaised_Taken_AndAnswered()
    {
        var taskId = await CreateTaskAsync(TaskState.Executing);
        var reader = Follow(taskId);
        await reader.UntilAsync(r => r.Events.Count > 0, "the snapshot");

        var first = await InterruptAsync(taskId, "web-1");
        var second = await InterruptAsync(taskId, "web-2");
        await reader.UntilAsync(r => r.Items("interruptions").Count(IsPending) == 2 && r.Task["hasPendingInterruptions"]!.GetValue<bool>(), "both interruptions");
        var raised = ModifiedOf(reader, first);
        await UntilQuietAsync(taskId);

        await Run<IDeploymentInterruptionService>(s => s.TakeResponsibilityAsync(first, "7"));
        await reader.UntilAsync(r => ModifiedOf(r, first) > raised, "that somebody took the first");
        await UntilQuietAsync(taskId);

        await Run<IDeploymentInterruptionService>(s => s.SubmitInterruptionAsync(first, new Dictionary<string, string> { ["Result"] = "Proceed" }));
        await reader.UntilAsync(r => !IsPending(Interruption(r, first)) && IsPending(Interruption(r, second)), "the answer to the first, while the second still waits");
        await UntilQuietAsync(taskId);

        await Run<IDeploymentInterruptionService>(s => s.SubmitInterruptionAsync(second, new Dictionary<string, string> { ["Result"] = "Proceed" }));
        await reader.UntilAsync(r => r.Items("interruptions").All(i => !IsPending(i)) && !r.Task["hasPendingInterruptions"]!.GetValue<bool>(), "that nothing waits for an answer any more");
    }

    [Fact]
    public async Task WhatAScriptReports_IsSeenAsAnOutput()
    {
        var taskId = await CreateTaskAsync(TaskState.Executing);
        var reader = Follow(taskId);
        await using var scope = CurrentScope.BeginLifetimeScope();
        var run = RunOf(scope, taskId);
        await reader.UntilAsync(r => r.Events.Count > 0, "the snapshot");

        await run.EmitAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "web-1", ScriptResult = new ScriptExecutionResult { Success = true, OutputStreamed = true, LogLines = [$"##squid[publishResult port=\"{Base64("8080")}\" host=\"{Base64("10.0.0.5")}\"]"] } }), CancellationToken.None);

        await reader.UntilAsync(r => r.Items("outputs").Count == 1, "where the app answers");
        var output = reader.Items("outputs")[0];
        (output["id"]!.GetValue<int>(), output["port"]!.GetValue<int>(), output["host"]!.GetValue<string>()).ShouldBe((1, 8080, "10.0.0.5"));
    }

    [Fact]
    public async Task ATaskTakenFromADeadServer_IsSeen_WithTheLineThatSaysSo()
    {
        var taskId = await CreateTaskAsync(TaskState.Executing);
        await LeaseAsync(taskId, "a-dead-server", DateTimeOffset.UtcNow.AddHours(-1));
        var reader = Follow(taskId);
        await reader.UntilAsync(r => r.State == TaskState.Executing, "the snapshot");

        var rows = await Run<IServerTaskLeaseDataProvider, int>(leases => leases.RecoverAsync(new StaleServerTask(taskId, TaskState.Executing, "a-dead-server"), TaskState.Paused, TimeSpan.FromMinutes(5)));
        await reader.UntilAsync(r => r.State == TaskState.Paused, "the recovery");

        await Run<IServerTaskService>(tasks => tasks.AddLogAsync(taskId, 1, ServerTaskLogCategory.Warning, "Its server stopped answering", "System"));
        await reader.UntilAsync(r => r.Lines.Count == 1, "the line about it");

        rows.ShouldBe(1);
    }

    [Fact]
    public async Task AReaderWhoReturns_GetsEveryLineItMissed_Once_HoweverMany()
    {
        // This server remembers 100 lines; the log is five times that and grows while it is read.
        var taskId = await CreateTaskAsync(TaskState.Executing);
        await StoreLinesAsync(taskId, 1, 550);

        var reader = Follow(taskId, after: 30);
        await reader.UntilAsync(r => r.Lines.Count >= 100, "the first page");
        await WriteLinesAsync(taskId, 551, 20);
        await reader.UntilAsync(r => r.Lines.Count == 540, "every line after its cursor");

        reader.Sequences.ShouldBe(Enumerable.Range(31, 540).Select(i => (long)i));
        reader.Frames[0].Data["resumed"]!.GetValue<bool>().ShouldBeTrue();
    }

    // What the deployment page does: it reads the details once and follows from the number they name, while the task goes on.
    [Fact]
    public async Task WhoReadsTheDetails_AndFollowsFromThere_MissesNoLine()
    {
        var taskId = await CreateTaskAsync(TaskState.Executing);
        await CurrentScope.Resolve<IDeploymentLogWriter>().AddActivityNodeAsync(taskId, null, "Deploy", DeploymentActivityLogNodeType.Task, DeploymentActivityLogNodeStatus.Running, 0);
        await StoreLinesAsync(taskId, 1, 30);
        var writing = WriteLinesAsync(taskId, 31, 60);

        var details = await Run<IServerTaskService, ServerTaskDetailsDto>(tasks => tasks.GetTaskDetailsAsync(taskId, tail: 1000));
        var reader = Follow(taskId, details.LastSequenceNumber);
        await writing;
        await reader.UntilAsync(r => r.Cursor == 90, "the last line");

        details.LastSequenceNumber.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(30);
        LinesOf(details.ActivityLogs).Union(reader.Sequences).Order().ShouldBe(Enumerable.Range(1, 90).Select(i => (long)i));
    }

    [Fact]
    public async Task TheDetails_AskTheDatabaseAsOften_ForManyStepsAsForOne_AndCarryTheLastLinesOfEach()
    {
        var small = await TaskWithStepsAsync(1);
        var large = await TaskWithStepsAsync(40);

        var (_, few) = await CountedDetailsAsync(small);
        var (details, many) = await CountedDetailsAsync(large);

        many.ShouldBe(few);
        details.ActivityLogs.SelectMany(root => root.Children).Select(step => string.Join(",", step.LogElements.Select(line => line.SequenceNumber))).ShouldBe(Enumerable.Range(0, 40).Select(i => $"{3 * i + 2},{3 * i + 3}"));

        async Task<(ServerTaskDetailsDto Details, int Selects)> CountedDetailsAsync(int taskId)
        {
            var before = Sql.SelectsOf(taskId);
            var read = await Run<IServerTaskService, ServerTaskDetailsDto>(tasks => tasks.GetTaskDetailsAsync(taskId, tail: 2));

            return (read, Sql.SelectsOf(taskId) - before);
        }
    }

    /// <summary>A task whose steps hold three lines each.</summary>
    private async Task<int> TaskWithStepsAsync(int count)
    {
        var taskId = await CreateTaskAsync(TaskState.Success);
        var writer = CurrentScope.Resolve<IDeploymentLogWriter>();
        var root = await writer.AddActivityNodeAsync(taskId, null, "Deploy", DeploymentActivityLogNodeType.Task, DeploymentActivityLogNodeStatus.Running, 0);
        var lines = new List<ServerTaskLog>();

        for (var i = 0; i < count; i++)
        {
            var step = await writer.AddActivityNodeAsync(taskId, root.Id, $"Step {i}", DeploymentActivityLogNodeType.Step, DeploymentActivityLogNodeStatus.Running, i);
            lines.AddRange(Enumerable.Range(3 * i + 1, 3).Select(n => new ServerTaskLog { ServerTaskId = taskId, ActivityNodeId = step.Id, MessageText = $"line {n}", OccurredAt = DateTimeOffset.UtcNow, SequenceNumber = n }));
        }

        await Run<IServerTaskLogDataProvider>(logs => logs.AddLogsAsync(lines));

        return taskId;
    }

    [Fact]
    public async Task OneChange_IsFourShortQueries_HoweverManyFollow()
    {
        var taskId = await CreateTaskAsync(TaskState.Executing);
        var readers = Enumerable.Range(0, 200).Select(_ => Follow(taskId)).ToList();
        foreach (var reader in readers) await reader.UntilAsync(r => r.Events.Count == 1, "the snapshot");
        var before = Sql.SelectsOf(taskId);

        await WriteLinesAsync(taskId, 1, 3);

        foreach (var reader in readers) await reader.UntilAsync(r => r.Lines.Count == 3, "the lines");
        (Sql.SelectsOf(taskId) - before).ShouldBeLessThanOrEqualTo(8, "one batch of lines is read once, or twice when its write is caught halfway, for all 200 readers");
    }

    // The change is written straight into the table and told by a second server's own signal and Redis connection: nothing on this server speaks up.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWaitingCall_IsWokenByAChangeMadeOnAnotherServer(bool untilDone)
    {
        var taskId = await CreateTaskAsync(TaskState.Executing);
        using var relay = new RedisLiveRelay(CurrentScope.Resolve<RedisCacheConnectionStringSetting>());
        var otherServer = new LiveSignal(relay);
        var waits = WaitAsync(taskId, 1, untilDone);
        await UntilQuietAsync(taskId);

        await Run<IRepository>(repository => repository.ExecuteUpdateAsync<ServerTask>(t => t.Id == taskId, s => s.SetProperty(t => t.State, TaskState.Success)));
        // The first messages may be sent before both servers are connected to Redis.
        while (!waits.IsCompleted && !_closing.IsCancellationRequested)
        {
            otherServer.Changed(LiveTopic.ServerTask(taskId));
            await Task.WhenAny(waits, Task.Delay(500));
        }

        (await waits).ShouldHaveSingleItem().State.ShouldBe(TaskState.Success);
    }

    [Fact]
    public async Task OneChange_IsAFewShortQueries_HoweverManyCallsWait()
    {
        const int callers = 50;
        var taskId = await CreateTaskAsync(TaskState.Executing);
        var waits = WaitAsync(taskId, callers, untilDone: false);
        // Each call reads twice for itself when it begins.
        await UntilQuietAsync(taskId, atLeast: 2 * callers + 1, quiet: 1_500);
        var before = Sql.SelectsOf(taskId);

        // A step that begins is no news to them: all of them look, and all of them wait on.
        await CurrentScope.Resolve<IDeploymentLogWriter>().AddActivityNodeAsync(taskId, null, "Ship", DeploymentActivityLogNodeType.Step, DeploymentActivityLogNodeStatus.Running, 1);
        await UntilQuietAsync(taskId, atLeast: before + 1, quiet: 1_500);

        (Sql.SelectsOf(taskId) - before).ShouldBeLessThanOrEqualTo(6, "a look is three queries: one look for those who asked first, one for those who asked while it ran");

        await Run<IServerTaskService>(tasks => tasks.TransitionStateAsync(taskId, TaskState.Executing, TaskState.Success));
        (await waits).ShouldAllBe(update => update.State == TaskState.Success);
    }

    private Task<ServerTaskProgressUpdateDto[]> WaitAsync(int taskId, int callers, bool untilDone)
        => Task.WhenAll(Enumerable.Range(0, callers).Select(_ => Run<IServerTaskProgressWaiter, ServerTaskProgressUpdateDto>(waiter => waiter.WaitAsync(new WaitServerTaskProgressRequest { TaskId = taskId, UntilDone = untilDone, WaitSeconds = 25 }, _closing.Token))));

    private LiveReader Follow(int taskId, long? after = null, int? tail = null) => LiveReader.Of(CurrentScope.Resolve<ILiveHub>().FollowAsync(LiveTopic.ServerTask(taskId), after, tail, _closing.Token));

    // A read still due from the step before would show the next one too, although nobody signalled it.
    private static async Task UntilQuietAsync(int taskId, int atLeast = 0, int quiet = 300)
    {
        for (var reads = -1; reads < atLeast || reads != Sql.SelectsOf(taskId); await Task.Delay(quiet)) reads = Sql.SelectsOf(taskId);
    }

    // The handlers the production container gives a deployment, as its runner drives them.
    private static IDeploymentLifecycle RunOf(ILifetimeScope scope, int taskId)
    {
        var run = scope.Resolve<IDeploymentLifecycle>();

        run.Initialize(new DeploymentTaskContext { ServerTaskId = taskId, AllTargets = [new Machine { Id = 1, Name = "web-1" }], Deployment = new Deployment { Id = 1 } });

        return run;
    }

    private static DeploymentEventContext Step(int order, string name) => new() { StepDisplayOrder = order, StepName = name, ActionName = name, MachineName = "web-1", ActionSortOrder = 1 };

    private static DeploymentActivityLogNodeStatus? StatusOf(LiveReader reader, string step) => (DeploymentActivityLogNodeStatus?)reader.Items("steps").FirstOrDefault(s => s["name"]!.GetValue<string>().Contains(step))?["status"]?.GetValue<int>();

    private static bool IsPending(System.Text.Json.Nodes.JsonObject interruption) => interruption["isPending"]!.GetValue<bool>();

    private static System.Text.Json.Nodes.JsonObject Interruption(LiveReader reader, int id) => reader.Items("interruptions").Single(i => i["id"]!.GetValue<int>() == id);

    private static DateTimeOffset ModifiedOf(LiveReader reader, int id) => Interruption(reader, id)["lastModifiedDate"]!.GetValue<DateTimeOffset>();

    private static IEnumerable<long> LinesOf(List<ServerTaskActivityNodeDto> nodes) => nodes.SelectMany(node => node.LogElements.Select(line => line.SequenceNumber).Concat(LinesOf(node.Children)));

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private async Task<int> InterruptAsync(int taskId, string machine) => (await Run<IDeploymentInterruptionService, DeploymentInterruption>(s => s.CreateInterruptionAsync(new CreateInterruptionRequest { ServerTaskId = taskId, DeploymentId = 1, InterruptionType = InterruptionType.ManualIntervention, StepDisplayOrder = 1, StepName = "Approve", ActionName = "Approve", MachineName = machine, SpaceId = 1 }))).Id;

    private async Task<int> CreateTaskAsync(string state)
    {
        var taskId = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => taskId = (await new TestDataBuilder(repository, unitOfWork).CreateServerTaskAsync(state)).Id);

        return taskId;
    }

    private Task LeaseAsync(int taskId, string owner, DateTimeOffset renewed) => Run<IRepository>(repository => repository.ExecuteUpdateAsync<ServerTask>(t => t.Id == taskId, s => s.SetProperty(t => t.LeaseOwner, owner).SetProperty(t => t.LeaseRenewedAt, renewed)));

    // Straight into the table, as lines written before anyone followed.
    private Task StoreLinesAsync(int taskId, int first, int count) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        await repository.InsertAllAsync(Enumerable.Range(first, count).Select(i => new ServerTaskLog { ServerTaskId = taskId, SequenceNumber = i, Category = ServerTaskLogCategory.Info, MessageText = $"line {i}", Source = "web-1", OccurredAt = DateTimeOffset.UtcNow }).ToList());
        await unitOfWork.SaveChangesAsync();
    });

    // Through the production writer, in its own batches.
    private async Task WriteLinesAsync(int taskId, int first, int count)
    {
        var writer = CurrentScope.Resolve<IDeploymentLogWriter>();

        for (var i = first; i < first + count; i++) await writer.AddLogAsync(taskId, i, ServerTaskLogCategory.Info, $"line {i}", "web-1");
    }

    private Task<List<long>> StoredSequencesAsync(int taskId) => Run<IServerTaskLogDataProvider, List<long>>(async logs => (await logs.GetLogsByTaskIdAsync(taskId)).Select(l => l.SequenceNumber).ToList());

    public new void Dispose()
    {
        _closing.Cancel();
        base.Dispose();
    }
}
