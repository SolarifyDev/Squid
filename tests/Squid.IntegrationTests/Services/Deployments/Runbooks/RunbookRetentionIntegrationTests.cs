using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Runbook;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.IntegrationTests.Services.Deployments.Runbooks;

public sealed class RunbookRetentionIntegrationTests : IntegrationTestBase<RunbookRetentionIntegrationTests>
{
    private static readonly string TestTopic = Guid.NewGuid().ToString("N");

    public RunbookRetentionIntegrationTests() : base("_runbook_retention_" + TestTopic, "squid_it_runbook_retention_" + TestTopic)
    {
    }

    [Fact]
    public async Task Retention_KeepsNewestRunsPerEnvironmentAndPreservesActiveAndCheckpointedRuns()
    {
        var (runbook, runs) = await SeedHistoryAsync(new(RunbookRunRetentionMode.Default));
        var expected = runs.Where(run => run.Kind != "old").Select(run => run.TaskId).ToArray();

        await Run<IRunbookRetentionService>(service => service.EnforceAsync(CancellationToken.None));
        await AssertHistoryAsync(runbook.Id, runs, expected);

        var delete = new DeleteRunbookCommand { Id = runbook.Id, ProjectId = runbook.ProjectId, SpaceId = runbook.SpaceId };
        await Run<IRunbookService>(async service =>
        {
            var conflict = await Should.ThrowAsync<RunbookConflictException>(() => service.DeleteRunbookAsync(delete));
            conflict.Code.ShouldBe("runbook.active_history");
        });

        var activeTaskId = runs.Single(run => run.Kind == "active").TaskId;
        var checkpointTaskId = runs.Single(run => run.Kind == "checkpoint").TaskId;
        var slot = new DispatchSlot(1, 2, 3);
        await Run<IInFlightScriptStore>(scripts => scripts.RecordDispatchedAsync(checkpointTaskId, slot, "unverified-ticket"));
        await Run<SquidDbContext>(async db =>
        {
            await db.Set<ServerTask>().Where(task => task.Id == activeTaskId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.State, "Unknown"));
            await db.Set<ServerTask>().Where(task => task.Id == checkpointTaskId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.CompletedTime, DateTimeOffset.UtcNow.AddHours(-1)));
        });

        await Run<IServerTaskLeaseReaperService>(reaper => reaper.ReapStaleAsync());
        await Run<IInFlightScriptStore>(async scripts =>
            (await scripts.ListAsync(checkpointTaskId)).ShouldHaveSingleItem().Ticket.ShouldBe("unverified-ticket"));

        await Run<IRunbookService>(async service =>
        {
            var conflict = await Should.ThrowAsync<RunbookConflictException>(() => service.DeleteRunbookAsync(delete));
            conflict.Code.ShouldBe("runbook.active_history");
        });
        await AssertHistoryAsync(runbook.Id, runs, expected);

        await Run<IInFlightScriptStore>(scripts => scripts.ClearIfCurrentAsync(checkpointTaskId, slot, "unverified-ticket"));
        await Run<IServerTaskLeaseReaperService>(reaper => reaper.ReapStaleAsync());
        await Run<IDeploymentCheckpointService>(async checkpoints =>
            (await checkpoints.LoadAsync(checkpointTaskId)).ShouldBeNull());

        // The unknown state still blocks deletion after the settled checkpoint is gone.
        await Run<IRunbookService>(async service =>
            (await Should.ThrowAsync<RunbookConflictException>(() => service.DeleteRunbookAsync(delete)))
                .Code.ShouldBe("runbook.active_history"));

        await Run<SquidDbContext>(db => db.Set<ServerTask>().Where(task => task.Id == activeTaskId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.State, TaskState.Success)));
        await Run<IRunbookService>(async service => (await service.DeleteRunbookAsync(delete)).Id.ShouldBe(runbook.Id));

        await AssertHistoryAsync(runbook.Id, runs, []);
        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<Runbook>().AnyAsync(item => item.Id == runbook.Id)).ShouldBeFalse();
            (await db.Set<RunbookSnapshot>().AnyAsync(item => item.RunbookId == runbook.Id)).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task Retention_MigratedNullPoliciesUseTheExistingPerEnvironmentDefault()
    {
        var (runbook, runs) = await SeedHistoryAsync(null);
        var originalTaskId = runs.Single(run => run.Kind == "old").TaskId;
        await Run<SquidDbContext>(async db =>
        {
            var space = await db.Set<Space>().SingleAsync(space => space.Id == runbook.SpaceId);
            space.DefaultRunbookRunRetentionPolicy = null;
            await db.SaveChangesAsync();

            // Insert terminal history in just one environment, beyond the existing default cap.
            await db.Database.ExecuteSqlAsync($"""
                WITH tasks AS (
                    INSERT INTO server_task (name, description, state, server_task_type, queue_time, completed_time,
                                             project_id, space_id, environment_id, has_warnings_or_errors, duration_seconds)
                    SELECT task.name, task.description, task.state, task.server_task_type, now(), now(),
                           task.project_id, task.space_id, task.environment_id, task.has_warnings_or_errors, task.duration_seconds
                    FROM server_task task CROSS JOIN generate_series(1, 101)
                    WHERE task.id = {originalTaskId}
                    RETURNING id
                )
                INSERT INTO runbook_run (runbook_id, snapshot_id, server_task_id, project_id, space_id,
                                         environment_id, initiated_by, created_date)
                SELECT run.runbook_id, run.snapshot_id, tasks.id, run.project_id, run.space_id,
                       run.environment_id, run.initiated_by, now()
                FROM tasks CROSS JOIN runbook_run run
                WHERE run.server_task_id = {originalTaskId}
                """);
        });
        await Run<IRunbookRetentionService>(service => service.EnforceAsync(CancellationToken.None));

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<RunbookRun>().AnyAsync(run => run.ServerTaskId == originalTaskId)).ShouldBeFalse();
            var counts = await db.Set<RunbookRun>().Where(run => run.RunbookId == runbook.Id)
                .GroupBy(run => run.EnvironmentId).Select(group => group.Count()).OrderBy(count => count).ToArrayAsync();
            counts.ShouldBe([2, 102]); // 100 newest, plus the older active and checkpointed runs.
        });
    }

    [Theory]
    [InlineData(RunbookRunRetentionMode.Forever, null)]
    [InlineData(RunbookRunRetentionMode.Days, 1)]
    public async Task Retention_AppliesRunbookOverrideAndKeepsLatestEvenWhenExpired(RunbookRunRetentionMode mode, int? quantity)
    {
        var (runbook, runs) = await SeedHistoryAsync(new(mode, quantity));
        var expected = runs.Where(run => mode == RunbookRunRetentionMode.Forever
                                         || run.Kind is "latest" or "active" or "checkpoint")
            .Select(run => run.TaskId).ToArray();

        await Run<IRunbookRetentionService>(service => service.EnforceAsync(CancellationToken.None));

        await AssertHistoryAsync(runbook.Id, runs, expected);
        await Run<SquidDbContext>(async db =>
        {
            var persisted = await db.Set<Runbook>().AsNoTracking().SingleAsync(item => item.Id == runbook.Id);
            (await db.Set<RunbookSnapshot>().AnyAsync(item => item.Id == persisted.PublishedSnapshotId)).ShouldBeTrue();
            var checkpointTaskId = runs.Single(run => run.Kind == "checkpoint").TaskId;
            (await db.Set<DeploymentExecutionCheckpoint>().AnyAsync(item => item.ServerTaskId == checkpointTaskId)).ShouldBeTrue();
        });
    }

    private async Task<(RunbookDto Runbook, List<(int TaskId, string Kind)> Runs)> SeedHistoryAsync(RunbookRunRetentionPolicy policy)
    {
        SquidProject project = null;
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var process = await builder.CreateProjectDeploymentProcessAsync("Retention project");
            project = await repository.GetByIdAsync<SquidProject>(process.ProjectId);
        });

        RunbookDto runbook = null;
        await Run<IRunbookService>(async service =>
        {
            runbook = await service.CreateRunbookAsync(new CreateRunbookCommand
            {
                Runbook = new CreateRunbookModel
                {
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId,
                    Name = "Retention Runbook"
                }
            });
        });

        var seeded = new List<(int TaskId, string Kind)>();
        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var runbookRow = await db.Set<Runbook>().SingleAsync(item => item.Id == runbook.Id);
            runbookRow.RunRetentionPolicy = policy;
            var firstEnvironment = await builder.CreateEnvironmentAsync("Retention environment one");
            var secondEnvironment = await builder.CreateEnvironmentAsync("Retention environment two");
            var space = await db.Set<Space>().FindAsync(project.SpaceId);
            if (space == null)
            {
                space = new Space { Id = project.SpaceId, Name = "Retention space", Slug = "retention-space" };
                db.Add(space);
            }
            space.DefaultRunbookRunRetentionPolicy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Runs, 2);

            var snapshot = new RunbookSnapshot
            {
                RunbookId = runbook.Id,
                Version = 1,
                PublishedAt = DateTimeOffset.UtcNow,
                PublishedBy = 8888,
                SnapshotData = [1],
                ContentHash = "retention-test"
            };
            db.Add(snapshot);
            await db.SaveChangesAsync();
            runbookRow.PublishedSnapshotId = snapshot.Id;
            await db.SaveChangesAsync();

            async Task AddRunAsync(int environmentId, string state, int daysAgo, string kind)
            {
                var createdAt = DateTimeOffset.UtcNow.AddDays(-daysAgo);
                var task = await builder.CreateServerTaskAsync(state);
                task.ServerTaskType = RunbookTaskTypes.Runbook;
                task.ProjectId = project.Id;
                task.SpaceId = project.SpaceId;
                task.EnvironmentId = environmentId;
                task.CreatedDate = createdAt;
                task.QueueTime = createdAt;
                task.CompletedTime = TaskState.IsTerminal(state) ? createdAt : null;
                task.ConcurrencyTag = $"runbook:{runbook.Id}:env-{environmentId}";

                var run = new RunbookRun
                {
                    RunbookId = runbook.Id,
                    SnapshotId = snapshot.Id,
                    ServerTaskId = task.Id,
                    Task = task,
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId,
                    EnvironmentId = environmentId,
                    InitiatedBy = 8888
                };
                db.Add(run);
                db.Add(new ServerTaskLog
                {
                    ServerTaskId = task.Id,
                    Category = ServerTaskLogCategory.Info,
                    MessageText = "Run output",
                    OccurredAt = createdAt,
                    SequenceNumber = 1
                });
                db.Add(new Squid.Core.Persistence.Entities.Deployments.ActivityLog
                {
                    ServerTaskId = task.Id,
                    Name = "Runbook",
                    NodeType = DeploymentActivityLogNodeType.Task,
                    StartedAt = createdAt
                });
                await db.SaveChangesAsync();
                // SaveChanges assigns CreatedDate on insert, so set the historical timestamp after seeding.
                await db.Set<RunbookRun>().Where(item => item.Id == run.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.CreatedDate, createdAt));

                if (kind == "checkpoint")
                {
                    db.Add(new DeploymentExecutionCheckpoint
                    {
                        ServerTaskId = task.Id,
                        LastCompletedBatchIndex = 0
                    });
                    await db.SaveChangesAsync();
                }

                seeded.Add((task.Id, kind));
            }

            await AddRunAsync(firstEnvironment.Id, TaskState.Success, 8, "latest");
            await AddRunAsync(firstEnvironment.Id, TaskState.Success, 9, "recent");
            await AddRunAsync(firstEnvironment.Id, TaskState.Success, 10, "old");
            await AddRunAsync(firstEnvironment.Id, TaskState.Failed, 30, "checkpoint");
            await AddRunAsync(firstEnvironment.Id, TaskState.Executing, 20, "active");
            await AddRunAsync(secondEnvironment.Id, TaskState.Success, 29, "latest");
            await AddRunAsync(secondEnvironment.Id, TaskState.Success, 30, "second-old");
        });

        return (runbook, seeded);
    }

    private Task AssertHistoryAsync(int runbookId, List<(int TaskId, string Kind)> runs, int[] expected)
    {
        var taskIds = runs.Select(run => run.TaskId).ToArray();
        Array.Sort(expected);
        return Run<SquidDbContext>(async db =>
        {
            (await db.Set<RunbookRun>().Where(run => run.RunbookId == runbookId)
                .Select(run => run.ServerTaskId).Order().ToArrayAsync()).ShouldBe(expected);
            (await db.Set<ServerTask>().Where(task => taskIds.Contains(task.Id))
                .Select(task => task.Id).Order().ToArrayAsync()).ShouldBe(expected);
            (await db.Set<ServerTaskLog>().Where(log => taskIds.Contains(log.ServerTaskId))
                .Select(log => log.ServerTaskId).Order().ToArrayAsync()).ShouldBe(expected);
            (await db.Set<Squid.Core.Persistence.Entities.Deployments.ActivityLog>().Where(log => taskIds.Contains(log.ServerTaskId))
                .Select(log => log.ServerTaskId).Order().ToArrayAsync()).ShouldBe(expected);
        });
    }
}
