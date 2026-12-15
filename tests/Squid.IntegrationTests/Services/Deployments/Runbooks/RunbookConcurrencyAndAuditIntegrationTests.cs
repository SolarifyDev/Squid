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
}
