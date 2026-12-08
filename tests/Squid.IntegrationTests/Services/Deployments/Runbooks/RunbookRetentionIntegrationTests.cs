using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Models.Deployments.Runbook;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.IntegrationTests.Services.Deployments.Runbooks;

public sealed class RunbookRetentionIntegrationTests : TestBase
{
    private static readonly string TestTopic = Guid.NewGuid().ToString("N");

    public RunbookRetentionIntegrationTests() : base("_runbook_retention_" + TestTopic, "squid_it_runbook_retention_" + TestTopic)
    {
    }

    [Fact]
    public async Task Retention_KeepsNewestRunsPerEnvironmentAndPreservesActiveAndCheckpointedRuns()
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
                    Name = "Retention Runbook",
                    RunRetentionPolicy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Default)
                }
            });
        });

        var seeded = new List<(int RunId, int TaskId, int EnvironmentId, string Kind)>();
        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var runbookRow = await db.Set<Runbook>().SingleAsync(item => item.Id == runbook.Id);
            var firstEnvironment = await builder.CreateEnvironmentAsync("Retention environment one");
            var secondEnvironment = await builder.CreateEnvironmentAsync("Retention environment two");
            var space = await db.Set<Space>().SingleAsync(item => item.Id == project.SpaceId);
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
                task.CompletedTime = state == TaskState.Executing ? null : createdAt;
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
                    InitiatedBy = 8888,
                    CreatedDate = createdAt,
                    LastModifiedDate = createdAt
                };
                db.Add(run);
                await db.SaveChangesAsync();

                if (kind == "checkpoint")
                {
                    db.Add(new DeploymentExecutionCheckpoint
                    {
                        ServerTaskId = task.Id,
                        LastCompletedBatchIndex = 0
                    });
                    await db.SaveChangesAsync();
                }

                seeded.Add((run.Id, task.Id, environmentId, kind));
            }

            await AddRunAsync(firstEnvironment.Id, TaskState.Success, 10, "expired");
            await AddRunAsync(firstEnvironment.Id, TaskState.Success, 9, "kept");
            await AddRunAsync(firstEnvironment.Id, TaskState.Success, 8, "kept");
            await AddRunAsync(firstEnvironment.Id, TaskState.Failed, 30, "checkpoint");
            await AddRunAsync(firstEnvironment.Id, TaskState.Executing, 20, "active");
            await AddRunAsync(secondEnvironment.Id, TaskState.Success, 30, "kept");
            await AddRunAsync(secondEnvironment.Id, TaskState.Success, 29, "kept");
        });

        await Run<IRunbookRetentionService>(service => service.EnforceAsync(CancellationToken.None));

        await Run<SquidDbContext>(async db =>
        {
            var remaining = await db.Set<RunbookRun>().AsNoTracking()
                .Where(item => item.RunbookId == runbook.Id).Select(item => item.ServerTaskId).ToListAsync();
            remaining.Count.ShouldBe(seeded.Count - 1);
            remaining.ShouldNotContain(seeded.Single(item => item.Kind == "expired").TaskId);
            remaining.ShouldContain(seeded.Single(item => item.Kind == "checkpoint").TaskId);
            remaining.ShouldContain(seeded.Single(item => item.Kind == "active").TaskId);
            foreach (var kept in seeded.Where(item => item.Kind == "kept"))
                remaining.ShouldContain(kept.TaskId);
        });

        await Run<IRunbookService>(async service =>
        {
            await Should.ThrowAsync<RunbookConflictException>(() => service.DeleteRunbookAsync(new DeleteRunbookCommand
            {
                Id = runbook.Id,
                ProjectId = project.Id,
                SpaceId = project.SpaceId
            }));
        });

        await Run<SquidDbContext>(async db =>
        {
            var active = seeded.Single(item => item.Kind == "active");
            var checkpointTaskId = seeded.Single(item => item.Kind == "checkpoint").TaskId;
            await db.Set<ServerTask>().Where(task => task.Id == active.TaskId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.State, TaskState.Success));
            await db.Set<DeploymentExecutionCheckpoint>().Where(checkpoint => checkpoint.ServerTaskId == checkpointTaskId)
                .ExecuteDeleteAsync();
        });

        await Run<IRunbookService>(async service =>
        {
            (await service.DeleteRunbookAsync(new DeleteRunbookCommand
            {
                Id = runbook.Id,
                ProjectId = project.Id,
                SpaceId = project.SpaceId
            })).Id.ShouldBe(runbook.Id);
        });

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<Runbook>().AnyAsync(item => item.Id == runbook.Id)).ShouldBeFalse();
            (await db.Set<RunbookSnapshot>().AnyAsync(item => item.RunbookId == runbook.Id)).ShouldBeFalse();
            (await db.Set<RunbookRun>().AnyAsync(item => item.RunbookId == runbook.Id)).ShouldBeFalse();
            var remainingTaskIds = await db.Set<ServerTask>().AsNoTracking()
                .Where(task => seeded.Select(item => item.TaskId).Contains(task.Id))
                .Select(task => task.Id).ToListAsync();
            remainingTaskIds.ShouldBeEmpty();
        });
    }
}
