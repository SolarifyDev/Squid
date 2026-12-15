using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Spaces;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Commands.Spaces;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Spaces;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.IntegrationTests.Services.Deployments.Runbooks;

public class RunbookConcurrencyAndAuditIntegrationTests
    : IntegrationTestBase<RunbookConcurrencyAndAuditIntegrationTests>
{
    public RunbookConcurrencyAndAuditIntegrationTests()
        : base("_runbook_concurrency_audit_", "squid_it_runbook_concurrency_audit_20261217")
    {
    }

    [Fact]
    public async Task EnvironmentDelete_ConcurrentDeletionsOfLastTwoAllowedEnvironments_PreventLostUpdate()
    {
        var project = await SeedProjectAsync(spaceId: 1, "env-race");
        var envA = await SeedEnvironmentAsync(spaceId: 1, $"race-a-{Guid.NewGuid():N}");
        var envB = await SeedEnvironmentAsync(spaceId: 1, $"race-b-{Guid.NewGuid():N}");

        var runbook = await CreateRunbookAsync(project, "Concurrent Env Runbook");
        await UpdateAllowedEnvironmentsAsync(runbook, [envA.Id, envB.Id]);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Hold an explicit FOR UPDATE lock on the runbook row while both delete transactions
        // start and reach the overlapping-runbook FOR UPDATE lock, then release so both race.
        var holderLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pidA = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pidB = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = Run<SquidDbContext>(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(timeout.Token);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM runbook WHERE id = {runbook.Id} FOR UPDATE", timeout.Token);
            holderLocked.SetResult();
            await releaseHolder.Task.WaitAsync(timeout.Token);
            await tx.CommitAsync(timeout.Token);
        });

        await holderLocked.Task.WaitAsync(timeout.Token);

        var outcomeA = string.Empty;
        var deleteA = Run<IEnvironmentService, SquidDbContext>(async (service, db) =>
        {
            await db.Database.OpenConnectionAsync(timeout.Token);
            pidA.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            try
            {
                await service.DeleteEnvironmentsAsync(
                    new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [envA.Id] }, timeout.Token);
                outcomeA = "deleted";
            }
            catch (RunbookConflictException ex) when (ex.Code == "runbook.environment_in_use")
            {
                outcomeA = "conflict";
            }
        });

        var outcomeB = string.Empty;
        var deleteB = Run<IEnvironmentService, SquidDbContext>(async (service, db) =>
        {
            await db.Database.OpenConnectionAsync(timeout.Token);
            pidB.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            try
            {
                await service.DeleteEnvironmentsAsync(
                    new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [envB.Id] }, timeout.Token);
                outcomeB = "deleted";
            }
            catch (RunbookConflictException ex) when (ex.Code == "runbook.environment_in_use")
            {
                outcomeB = "conflict";
            }
        });

        try
        {
            var backendA = await pidA.Task.WaitAsync(timeout.Token);
            var backendB = await pidB.Task.WaitAsync(timeout.Token);
            await WaitUntilBlockedAsync(backendA, timeout.Token);
            await WaitUntilBlockedAsync(backendB, timeout.Token);
        }
        finally
        {
            releaseHolder.TrySetResult();
        }

        await holder;
        await Task.WhenAll(deleteA, deleteB);
        var outcomes = new[] { outcomeA, outcomeB };

        outcomes.Count(o => o == "deleted").ShouldBe(1);
        outcomes.Count(o => o == "conflict").ShouldBe(1);

        await Run<SquidDbContext>(async db =>
        {
            var envAExists = await db.Set<DeploymentEnvironment>().AnyAsync(e => e.Id == envA.Id);
            var envBExists = await db.Set<DeploymentEnvironment>().AnyAsync(e => e.Id == envB.Id);
            (envAExists ^ envBExists).ShouldBeTrue();

            var persisted = await db.Set<Runbook>().AsNoTracking().SingleAsync(r => r.Id == runbook.Id);
            persisted.AllowedEnvironmentIds.ShouldBe(envAExists ? [envA.Id] : [envB.Id]);
        });
    }

    [Fact]
    public async Task ProjectDelete_ConcurrentWithRunbookCreate_SerializesWithoutLeavingOrphans()
    {
        var project = await SeedProjectAsync(spaceId: 1, "proj-race");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var observer = new PauseOnCreateObserver();
        var deleteBackend = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var createTask = Run<IRunbookService, RunbookDto>(
            service => service.CreateRunbookAsync(new CreateRunbookCommand
            {
                Runbook = new CreateRunbookModel
                {
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId,
                    Name = "Created During Project Delete"
                }
            }, timeout.Token),
            builder => builder.RegisterInstance(observer).As<IRunbookAggregateWriteObserver>());

        await observer.Paused.Task.WaitAsync(timeout.Token);

        var deleteTask = Run<IProjectService, SquidDbContext>(async (projects, db) =>
        {
            await db.Database.OpenConnectionAsync(timeout.Token);
            deleteBackend.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);

            var result = await projects.DeleteProjectsAsync(
                new DeleteProjectsCommand { SpaceId = project.SpaceId, Ids = [project.Id] },
                timeout.Token);
            result.Data.FailIds.ShouldBeEmpty();
        });

        try
        {
            var pid = await deleteBackend.Task.WaitAsync(timeout.Token);
            await WaitUntilBlockedAsync(pid, timeout.Token);
        }
        finally
        {
            observer.Continue.TrySetResult();
        }

        var created = await createTask;
        await deleteTask;

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<SquidProject>().AnyAsync(p => p.Id == project.Id)).ShouldBeFalse();
            (await db.Set<Runbook>().AnyAsync(r => r.Id == created.Id)).ShouldBeFalse();
            (await db.Set<DeploymentProcess>().AnyAsync(p => p.Id == created.ProcessId)).ShouldBeFalse();
            (await db.Set<VariableSet>().AnyAsync(v => v.Id == created.VariableSetId)).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task SpaceDelete_ConcurrentWithRunbookCreate_SerializesWithoutLeavingOrphans()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var space = await Run<ISpaceService, SpaceDto>(spaces =>
            spaces.CreateAsync(new CreateSpaceCommand { Name = $"Race {suffix}", Slug = $"race-{suffix}" }));
        var project = await SeedProjectAsync(spaceId: space.Id, $"space-race-{suffix}");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var observer = new PauseOnCreateObserver();
        var deleteBackend = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var createTask = Run<IRunbookService, RunbookDto>(
            service => service.CreateRunbookAsync(new CreateRunbookCommand
            {
                Runbook = new CreateRunbookModel
                {
                    ProjectId = project.Id,
                    SpaceId = space.Id,
                    Name = "Created During Space Delete"
                }
            }, timeout.Token),
            builder => builder.RegisterInstance(observer).As<IRunbookAggregateWriteObserver>());

        await observer.Paused.Task.WaitAsync(timeout.Token);

        var deleteTask = Run<ISpaceService, SquidDbContext>(async (spaces, db) =>
        {
            await db.Database.OpenConnectionAsync(timeout.Token);
            deleteBackend.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);

            await spaces.DeleteAsync(space.Id, timeout.Token);
        });

        try
        {
            var pid = await deleteBackend.Task.WaitAsync(timeout.Token);
            await WaitUntilBlockedAsync(pid, timeout.Token);
        }
        finally
        {
            observer.Continue.TrySetResult();
        }

        var created = await createTask;
        await deleteTask;

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<Space>().AnyAsync(s => s.Id == space.Id)).ShouldBeFalse();
            (await db.Set<Runbook>().AnyAsync(r => r.Id == created.Id)).ShouldBeFalse();
            (await db.Set<DeploymentProcess>().AnyAsync(p => p.Id == created.ProcessId)).ShouldBeFalse();
            (await db.Set<VariableSet>().AnyAsync(v => v.Id == created.VariableSetId)).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task SpaceDelete_ConcurrentWithRunbookRetention_CompletesWithoutDeadlock()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var space = await Run<ISpaceService, SpaceDto>(spaces =>
            spaces.CreateAsync(new CreateSpaceCommand { Name = $"RetRace {suffix}", Slug = $"retrace-{suffix}" }));
        var project = await SeedProjectAsync(spaceId: space.Id, $"ret-race-{suffix}");
        var env = await SeedEnvironmentAsync(spaceId: space.Id, $"ret-env-{suffix}");
        var runbook = await CreateRunbookAsync(project, "Retention Race Runbook");

        await Run<SquidDbContext>(async db =>
        {
            var spaceRow = await db.Set<Space>().SingleAsync(s => s.Id == space.Id);
            spaceRow.DefaultRunbookRunRetentionPolicy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Runs, 1);

            var snapshot = new RunbookSnapshot
            {
                RunbookId = runbook.Id,
                Version = 1,
                PublishedAt = DateTimeOffset.UtcNow,
                PublishedBy = 8888,
                SnapshotData = [1],
                ContentHash = $"ret-race-{suffix}"
            };
            db.Set<RunbookSnapshot>().Add(snapshot);
            await db.SaveChangesAsync();

            var runbookRow = await db.Set<Runbook>().SingleAsync(r => r.Id == runbook.Id);
            runbookRow.PublishedSnapshotId = snapshot.Id;

            for (var i = 0; i < 2; i++)
            {
                var createdAt = DateTimeOffset.UtcNow.AddDays(-(i + 1));
                var task = new ServerTask
                {
                    Name = "Runbook",
                    Description = $"Retention race {i}",
                    QueueTime = createdAt,
                    CompletedTime = createdAt,
                    State = TaskState.Success,
                    ServerTaskType = RunbookTaskTypes.Runbook,
                    SpaceId = space.Id,
                    ProjectId = project.Id,
                    EnvironmentId = env.Id,
                    BusinessProcessState = TaskState.Success,
                    StateOrder = 1,
                    Weight = 1,
                    ConcurrencyTag = $"runbook:{runbook.Id}:env-{env.Id}",
                    DataVersion = Guid.NewGuid().ToByteArray()
                };
                db.Set<ServerTask>().Add(task);
                await db.SaveChangesAsync();

                db.Set<RunbookRun>().Add(new RunbookRun
                {
                    RunbookId = runbook.Id,
                    SnapshotId = snapshot.Id,
                    ServerTaskId = task.Id,
                    ProjectId = project.Id,
                    SpaceId = space.Id,
                    EnvironmentId = env.Id,
                    InitiatedBy = 8888
                });
            }

            await db.SaveChangesAsync();
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var holderLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deletePid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retentionPid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = Run<SquidDbContext>(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(timeout.Token);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM space WHERE id = {space.Id} FOR UPDATE", timeout.Token);
            holderLocked.SetResult();
            await releaseHolder.Task.WaitAsync(timeout.Token);
            await tx.CommitAsync(timeout.Token);
        });

        await holderLocked.Task.WaitAsync(timeout.Token);

        var deleteTask = Run<ISpaceService, SquidDbContext>(async (spaces, db) =>
        {
            await db.Database.OpenConnectionAsync(timeout.Token);
            deletePid.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            await spaces.DeleteAsync(space.Id, timeout.Token);
        });

        var retentionTask = Run<IRunbookRetentionService, SquidDbContext>(async (retention, db) =>
        {
            await db.Database.OpenConnectionAsync(timeout.Token);
            retentionPid.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            await retention.EnforceAsync(timeout.Token);
        });

        try
        {
            await WaitUntilBlockedAsync(await deletePid.Task.WaitAsync(timeout.Token), timeout.Token);
            await WaitUntilBlockedAsync(await retentionPid.Task.WaitAsync(timeout.Token), timeout.Token);
        }
        finally
        {
            releaseHolder.TrySetResult();
        }

        await holder;
        await Task.WhenAll(deleteTask, retentionTask);

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<Space>().AnyAsync(s => s.Id == space.Id)).ShouldBeFalse();
            (await db.Set<Runbook>().AnyAsync(r => r.Id == runbook.Id)).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task EnvironmentDelete_ConcurrentWithUnrestrictedRunbookRunCreate_SerializesWithoutOrphanRun()
    {
        var project = await SeedProjectAsync(spaceId: 1, "env-run-race");
        var env = await SeedEnvironmentAsync(spaceId: 1, $"env-run-{Guid.NewGuid():N}");
        var runbook = await CreateRunbookAsync(project, "Unrestricted Runbook");

        var snapshotId = await Run<SquidDbContext, int>(async db =>
        {
            var snapshot = new RunbookSnapshot
            {
                RunbookId = runbook.Id,
                Version = 1,
                PublishedAt = DateTimeOffset.UtcNow,
                PublishedBy = 8888,
                SnapshotData = [1],
                ContentHash = $"env-run-race-{Guid.NewGuid():N}"
            };
            db.Set<RunbookSnapshot>().Add(snapshot);
            await db.SaveChangesAsync();

            var row = await db.Set<Runbook>().SingleAsync(r => r.Id == runbook.Id);
            row.PublishedSnapshotId = snapshot.Id;
            await db.SaveChangesAsync();
            return snapshot.Id;
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var holderLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deletePid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var createPid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = Run<SquidDbContext>(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(timeout.Token);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM environment WHERE id = {env.Id} FOR UPDATE", timeout.Token);
            holderLocked.SetResult();
            await releaseHolder.Task.WaitAsync(timeout.Token);
            await tx.CommitAsync(timeout.Token);
        });

        await holderLocked.Task.WaitAsync(timeout.Token);

        var deleteOutcome = string.Empty;
        var deleteTask = Run<IEnvironmentService, SquidDbContext>(async (environments, db) =>
        {
            await db.Database.OpenConnectionAsync(timeout.Token);
            deletePid.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            try
            {
                await environments.DeleteEnvironmentsAsync(
                    new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [env.Id] }, timeout.Token);
                deleteOutcome = "deleted";
            }
            catch (RunbookConflictException ex) when (ex.Code == "runbook.active_run_exists")
            {
                deleteOutcome = "blocked_active_run";
            }
        });

        var createOutcome = string.Empty;
        var createRunTask = Run<IRunbookRunDataProvider, SquidDbContext>(async (runProvider, db) =>
        {
            await db.Database.OpenConnectionAsync(timeout.Token);
            createPid.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            var task = new ServerTask
            {
                Name = "Runbook",
                Description = "Concurrent run create",
                QueueTime = DateTimeOffset.UtcNow,
                State = TaskState.Pending,
                ServerTaskType = RunbookTaskTypes.Runbook,
                SpaceId = 1,
                ProjectId = project.Id,
                EnvironmentId = env.Id,
                BusinessProcessState = "Queued",
                StateOrder = 1,
                Weight = 1,
                ConcurrencyTag = $"runbook:{runbook.Id}:env-{env.Id}",
                DataVersion = Guid.NewGuid().ToByteArray()
            };
            var run = new RunbookRun
            {
                RunbookId = runbook.Id,
                SnapshotId = snapshotId,
                ProjectId = project.Id,
                SpaceId = 1,
                EnvironmentId = env.Id,
                InitiatedBy = 8888,
                Task = task
            };
            try
            {
                await runProvider.CreateAsync(run, timeout.Token);
                createOutcome = "created";
            }
            catch (RunbookEntityNotFoundException)
            {
                createOutcome = "env_not_found";
            }
        });

        try
        {
            await WaitUntilBlockedAsync(await deletePid.Task.WaitAsync(timeout.Token), timeout.Token);
            await WaitUntilBlockedAsync(await createPid.Task.WaitAsync(timeout.Token), timeout.Token);
        }
        finally
        {
            releaseHolder.TrySetResult();
        }

        await holder;
        await Task.WhenAll(deleteTask, createRunTask);

        await Run<SquidDbContext>(async db =>
        {
            var envExists = await db.Set<DeploymentEnvironment>().AnyAsync(e => e.Id == env.Id);
            var runExists = await db.Set<RunbookRun>().AnyAsync(r => r.RunbookId == runbook.Id && r.EnvironmentId == env.Id);

            // Never allow an orphan run referencing a deleted environment.
            (envExists == runExists).ShouldBeTrue();
            if (envExists)
            {
                deleteOutcome.ShouldBe("blocked_active_run");
                createOutcome.ShouldBe("created");
            }
            else
            {
                deleteOutcome.ShouldBe("deleted");
                createOutcome.ShouldBe("env_not_found");
            }
        });
    }

    [Fact]
    public async Task EnvironmentDelete_ConcurrentWithUpdateRunbookAllowedEnvironments_SerializesWithoutDanglingReference()
    {
        var project = await SeedProjectAsync(spaceId: 1, "env-upd-race");
        var envA = await SeedEnvironmentAsync(spaceId: 1, $"upd-a-{Guid.NewGuid():N}");
        var envB = await SeedEnvironmentAsync(spaceId: 1, $"upd-b-{Guid.NewGuid():N}");
        var runbook = await CreateRunbookAsync(project, "Update Env Race Runbook");
        await UpdateAllowedEnvironmentsAsync(runbook, [envA.Id]);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var holderLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deletePid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var updatePid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = Run<SquidDbContext>(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(timeout.Token);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM environment WHERE id = {envB.Id} FOR UPDATE", timeout.Token);
            holderLocked.SetResult();
            await releaseHolder.Task.WaitAsync(timeout.Token);
            await tx.CommitAsync(timeout.Token);
        });

        await holderLocked.Task.WaitAsync(timeout.Token);

        var deleteTask = Run<IEnvironmentService, SquidDbContext>(async (environments, db) =>
        {
            await db.Database.OpenConnectionAsync(timeout.Token);
            deletePid.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            await environments.DeleteEnvironmentsAsync(
                new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [envB.Id] }, timeout.Token);
        });

        var updateOutcome = string.Empty;
        var updateTask = Run<IRunbookService, SquidDbContext>(async (service, db) =>
        {
            await db.Database.OpenConnectionAsync(timeout.Token);
            updatePid.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            try
            {
                await service.UpdateRunbookAsync(new UpdateRunbookCommand
                {
                    Id = runbook.Id,
                    ProjectId = runbook.ProjectId,
                    SpaceId = runbook.SpaceId,
                    Runbook = new UpdateRunbookModel
                    {
                        Name = runbook.Name,
                        AllowedEnvironmentIds = [envA.Id, envB.Id]
                    }
                }, timeout.Token);
                updateOutcome = "updated";
            }
            catch (RunbookValidationException ex) when (ex.Code == "runbook.invalid_allowed_environments")
            {
                updateOutcome = "rejected_invalid_env";
            }
        });

        try
        {
            await WaitUntilBlockedAsync(await deletePid.Task.WaitAsync(timeout.Token), timeout.Token);
            await WaitUntilBlockedAsync(await updatePid.Task.WaitAsync(timeout.Token), timeout.Token);
        }
        finally
        {
            releaseHolder.TrySetResult();
        }

        await holder;
        await Task.WhenAll(deleteTask, updateTask);

        updateOutcome.ShouldBeOneOf("updated", "rejected_invalid_env");

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<DeploymentEnvironment>().AnyAsync(e => e.Id == envB.Id)).ShouldBeFalse();
            var persisted = await db.Set<Runbook>().AsNoTracking().SingleAsync(r => r.Id == runbook.Id);
            persisted.AllowedEnvironmentIds.ShouldBe([envA.Id]);
        });
    }

    [Fact]
    public async Task EnvironmentDelete_ConcurrentWithCopyRunbook_SerializesWithoutDanglingReference()
    {
        var project = await SeedProjectAsync(spaceId: 1, "env-copy-race");
        var envA = await SeedEnvironmentAsync(spaceId: 1, $"copy-a-{Guid.NewGuid():N}");
        var envB = await SeedEnvironmentAsync(spaceId: 1, $"copy-b-{Guid.NewGuid():N}");
        var source = await CreateRunbookAsync(project, "Copy Source Runbook");
        await UpdateAllowedEnvironmentsAsync(source, [envA.Id, envB.Id]);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var observer = new PauseOnCopyObserver();
        var deleteBackend = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var copyTask = Run<IRunbookService, RunbookDto>(
            service => service.CopyRunbookAsync(new CopyRunbookCommand
            {
                SourceRunbookId = source.Id,
                ProjectId = project.Id,
                SpaceId = project.SpaceId,
                Name = "Copied During Env Delete"
            }, timeout.Token),
            builder => builder.RegisterInstance(observer).As<IRunbookAggregateWriteObserver>());

        await observer.Paused.Task.WaitAsync(timeout.Token);

        var deleteTask = Run<IEnvironmentService, SquidDbContext>(async (environments, db) =>
        {
            await db.Database.OpenConnectionAsync(timeout.Token);
            deleteBackend.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            var result = await environments.DeleteEnvironmentsAsync(
                new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [envB.Id] }, timeout.Token);
            result.Data.FailIds.ShouldBeEmpty();
        });

        try
        {
            var pid = await deleteBackend.Task.WaitAsync(timeout.Token);
            await WaitUntilBlockedAsync(pid, timeout.Token);
        }
        finally
        {
            observer.Continue.TrySetResult();
        }

        var copied = await copyTask;
        await deleteTask;

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<DeploymentEnvironment>().AnyAsync(e => e.Id == envB.Id)).ShouldBeFalse();
            var persistedSource = await db.Set<Runbook>().AsNoTracking().SingleAsync(r => r.Id == source.Id);
            var persistedCopy = await db.Set<Runbook>().AsNoTracking().SingleAsync(r => r.Id == copied.Id);

            persistedSource.AllowedEnvironmentIds.ShouldBe([envA.Id]);
            persistedCopy.AllowedEnvironmentIds.ShouldBe([envA.Id]);
        });
    }

    [Fact]
    public async Task DocumentAuditFailure_InsidePostgresTransaction_RollsBackSavepointWithoutPoisoningOuterTx()
    {
        const string marker = "POISON_AUDIT_SAVEPOINT_TEST";
        var triggerName = $"tr_fail_audit_{Guid.NewGuid():N}"[..40];
        var functionName = $"fn_fail_audit_{Guid.NewGuid():N}"[..40];
        var createdEnvId = 0;

        await Run<SquidDbContext>(async db =>
        {
            await db.Database.ExecuteSqlRawAsync($"""
                CREATE OR REPLACE FUNCTION {functionName}() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.references_json::text LIKE '%{marker}%' THEN
                        RAISE EXCEPTION 'Simulated audit persistence failure';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER {triggerName}
                    BEFORE INSERT ON event
                    FOR EACH ROW
                    EXECUTE FUNCTION {functionName}();
                """);
        });

        try
        {
            await Run<IGenericDataProvider, SquidDbContext>(async (tx, db) =>
            {
                await tx.ExecuteInTransactionAsync(async ct =>
                {
                    var env = new DeploymentEnvironment
                    {
                        SpaceId = 1,
                        Name = $"{marker}-{Guid.NewGuid():N}",
                        Slug = $"poison-audit-{Guid.NewGuid():N}"
                    };
                    db.Set<DeploymentEnvironment>().Add(env);
                    await db.SaveChangesAsync(ct);
                    createdEnvId = env.Id;

                    // Outer PostgreSQL transaction must still be healthy (not 25P02 aborted)
                    // after the best-effort audit insert failed inside its savepoint.
                    var reloaded = await db.Set<DeploymentEnvironment>()
                        .SingleAsync(e => e.Id == env.Id, ct);
                    reloaded.Description = "Updated after failed audit in same transaction";
                    await db.SaveChangesAsync(ct);
                });
            });

            await Run<SquidDbContext>(async db =>
            {
                var persisted = await db.Set<DeploymentEnvironment>().AsNoTracking()
                    .SingleOrDefaultAsync(e => e.Id == createdEnvId);
                persisted.ShouldNotBeNull();
                persisted.Description.ShouldBe("Updated after failed audit in same transaction");

                var auditRows = await db.Set<Event>().AsNoTracking()
                    .Where(e => e.DocumentId == createdEnvId)
                    .ToListAsync();
                auditRows.ShouldBeEmpty();
            });
        }
        finally
        {
            await Run<SquidDbContext>(async db =>
            {
                await db.Database.ExecuteSqlRawAsync($"""
                    DROP TRIGGER IF EXISTS {triggerName} ON event;
                    DROP FUNCTION IF EXISTS {functionName}();
                    """);
            });
        }
    }

    [Fact]
    public async Task GenericDataProvider_NestedExplicitIsolationLevel_ThrowsInsideRealPostgresTransaction()
    {
        await Run<IGenericDataProvider>(async tx =>
        {
            await tx.ExecuteInTransactionAsync(async ct =>
            {
                await Should.ThrowAsync<InvalidOperationException>(() =>
                    tx.ExecuteInTransactionAsync(_ => Task.FromResult(1), IsolationLevel.RepeatableRead, ct));
            });
        });
    }

    [Fact]
    public async Task QueryIndexesMigration_CreatesAllExpectedIndexes_AndIsIdempotent()
    {
        var sql = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, "20261217_add_runbook_query_indexes.sql"));

        await Run<SquidDbContext>(async db =>
        {
            var indexes = await db.Database.SqlQueryRaw<string>("""
                SELECT indexname AS "Value"
                FROM pg_indexes
                WHERE schemaname = current_schema()
                  AND indexname IN (
                      'ix_runbook_run_environment_id',
                      'ix_runbook_run_space_id',
                      'ix_server_task_active_runbook_queue'
                  )
                """).ToListAsync();

            indexes.ShouldContain("ix_runbook_run_environment_id");
            indexes.ShouldContain("ix_runbook_run_space_id");
            indexes.ShouldContain("ix_server_task_active_runbook_queue");

            await using var transaction = await db.Database.BeginTransactionAsync();
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
            await command.ExecuteNonQueryAsync();
            await transaction.RollbackAsync();
        });
    }

    private async Task WaitUntilBlockedAsync(int backendPid, CancellationToken ct)
    {
        await Run<SquidDbContext>(async db =>
        {
            while (!await db.Database
                       .SqlQuery<bool>($"""SELECT cardinality(pg_blocking_pids({backendPid})) > 0 AS "Value" """)
                       .SingleAsync(ct))
            {
                await Task.Delay(25, ct);
            }
        });
    }

    private async Task<SquidProject> SeedProjectAsync(int spaceId, string prefix)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        return await Run<SquidDbContext, SquidProject>(async db =>
        {
            var process = new DeploymentProcess
            {
                SpaceId = spaceId,
                ProcessKind = DeploymentProcessKind.ProjectDeployment,
                OwnerId = null
            };
            db.Set<DeploymentProcess>().Add(process);
            await db.SaveChangesAsync();

            var variableSet = new VariableSet
            {
                Name = $"{prefix}-{suffix}",
                OwnerType = VariableSetOwnerType.Project,
                OwnerId = 0,
                SpaceId = spaceId,
                RelatedDocumentIds = "[]"
            };
            db.Set<VariableSet>().Add(variableSet);
            await db.SaveChangesAsync();

            var project = new SquidProject
            {
                Name = $"{prefix}-{suffix}",
                Slug = $"{prefix}-{suffix}",
                DeploymentProcessId = process.Id,
                VariableSetId = variableSet.Id,
                ProjectGroupId = 1,
                LifecycleId = 1,
                AutoCreateRelease = false,
                Json = string.Empty,
                IncludedLibraryVariableSetIds = "[]",
                SpaceId = spaceId
            };
            db.Set<SquidProject>().Add(project);
            await db.SaveChangesAsync();

            process.ProjectId = project.Id;
            variableSet.OwnerId = project.Id;
            await db.SaveChangesAsync();

            return project;
        });
    }

    [Fact]
    public async Task RunbookUpdate_WhenEntityAlreadyTrackedInSameScope_ReadsFreshPostLockStateAndPreservesConcurrentUpdates()
    {
        var project = await SeedProjectAsync(spaceId: 1, "tracked-stale");
        var envA = await SeedEnvironmentAsync(spaceId: 1, $"stale-a-{Guid.NewGuid():N}");
        var envB = await SeedEnvironmentAsync(spaceId: 1, $"stale-b-{Guid.NewGuid():N}");

        var runbook = await CreateRunbookAsync(project, "Tracked Runbook");
        await UpdateAllowedEnvironmentsAsync(runbook, [envA.Id]);

        await Run<SquidDbContext, IRunbookService>(async (scopedDb, service) =>
        {
            // Simulate a prior operation in the same multi-operation PlanService.Apply scope tracking the Runbook.
            var tracked = await scopedDb.Set<Runbook>().SingleAsync(r => r.Id == runbook.Id);
            tracked.AllowedEnvironmentIds.ShouldBe([envA.Id]);
            (tracked.RunRetentionPolicy ?? new(RunbookRunRetentionMode.Default))
                .ShouldBe(new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Default));

            // A concurrent request commits new AllowedEnvironmentIds and RunRetentionPolicy in a separate scope.
            await Run<IRunbookService>(otherService => otherService.UpdateRunbookAsync(new UpdateRunbookCommand
            {
                Id = runbook.Id,
                ProjectId = project.Id,
                SpaceId = 1,
                Runbook = new UpdateRunbookModel
                {
                    Name = "Tracked Runbook",
                    AllowedEnvironmentIds = [envA.Id, envB.Id],
                    RunRetentionPolicy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Runs, 25)
                }
            }));

            // Update only the name in the first scope; must see and preserve the fresh post-lock state.
            var updated = await service.UpdateRunbookAsync(new UpdateRunbookCommand
            {
                Id = runbook.Id,
                ProjectId = project.Id,
                SpaceId = 1,
                Runbook = new UpdateRunbookModel
                {
                    Name = "Renamed After Concurrent Update"
                }
            });

            updated.Name.ShouldBe("Renamed After Concurrent Update");
            updated.AllowedEnvironmentIds.ShouldBe([envA.Id, envB.Id]);
            updated.RunRetentionPolicy.ShouldBe(new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Runs, 25));
        });

        await Run<SquidDbContext>(async db =>
        {
            var persisted = await db.Set<Runbook>().AsNoTracking().SingleAsync(r => r.Id == runbook.Id);
            persisted.Name.ShouldBe("Renamed After Concurrent Update");
            persisted.AllowedEnvironmentIds.ShouldBe([envA.Id, envB.Id]);
            persisted.RunRetentionPolicy.ShouldBe(new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Runs, 25));
        });
    }

    private async Task<DeploymentEnvironment> SeedEnvironmentAsync(int spaceId, string name)
    {
        return await Run<SquidDbContext, DeploymentEnvironment>(async db =>
        {
            var env = new DeploymentEnvironment
            {
                SpaceId = spaceId,
                Name = name,
                Slug = name.ToLowerInvariant()
            };
            db.Set<DeploymentEnvironment>().Add(env);
            await db.SaveChangesAsync();
            return env;
        });
    }

    private Task<RunbookDto> CreateRunbookAsync(SquidProject project, string name) =>
        Run<IRunbookService, RunbookDto>(service => service.CreateRunbookAsync(new CreateRunbookCommand
        {
            Runbook = new CreateRunbookModel
            {
                ProjectId = project.Id,
                SpaceId = project.SpaceId,
                Name = name
            }
        }));

    private Task UpdateAllowedEnvironmentsAsync(RunbookDto runbook, int[] allowedEnvironmentIds) =>
        Run<IRunbookService>(service => service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = runbook.Id,
            ProjectId = runbook.ProjectId,
            SpaceId = runbook.SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = runbook.Name,
                AllowedEnvironmentIds = allowedEnvironmentIds
            }
        }));

    private sealed class PauseOnCreateObserver : IRunbookAggregateWriteObserver
    {
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task AfterCreateStageAsync(
            RunbookAggregateCreateStage stage,
            int runbookId,
            int processId,
            int variableSetId,
            CancellationToken cancellationToken = default)
        {
            if (stage == RunbookAggregateCreateStage.RunbookInserted)
            {
                Paused.TrySetResult();
                await Continue.Task.WaitAsync(cancellationToken);
            }
        }

        public Task AfterCopyStageAsync(
            RunbookAggregateCopyStage stage,
            int runbookId,
            int processId,
            int variableSetId,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task BeforeBusinessSaveAsync(
            RunbookAggregateCreateStage stage,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class PauseOnCopyObserver : IRunbookAggregateWriteObserver
    {
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task AfterCreateStageAsync(
            RunbookAggregateCreateStage stage,
            int runbookId,
            int processId,
            int variableSetId,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task AfterCopyStageAsync(
            RunbookAggregateCopyStage stage,
            int runbookId,
            int processId,
            int variableSetId,
            CancellationToken cancellationToken = default)
        {
            if (stage == RunbookAggregateCopyStage.RunbookInserted)
            {
                Paused.TrySetResult();
                await Continue.Task.WaitAsync(cancellationToken);
            }
        }

        public Task BeforeBusinessSaveAsync(
            RunbookAggregateCreateStage stage,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
