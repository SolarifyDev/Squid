using Squid.Core.Services.OctopusImport.SourceMap;
using Squid.Message.Models.OctopusImport;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Rollback;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.Release;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Enums.Events;
using Squid.Message.Enums.Deployments;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Services.Deployments.Releases;

/// <summary>
/// Deleting a release against real Postgres: a release with deployment history is refused and everything stays, an undeployed release is
/// deleted with its selected packages, and only the successful delete leaves a DocumentDeleted audit event (Release is an audited document).
/// </summary>
public class ReleaseDeleteIntegrationTests : IntegrationTestBase<ReleaseDeleteIntegrationTests>
{
    private const int SpaceId = 1;
    private const int SelectedPackages = 2;

    public ReleaseDeleteIntegrationTests() : base("ReleaseDelete", "squid_it_release_delete")
    {
    }

    private sealed record SeededRelease(int ProjectId, int ChannelId, int EnvironmentId, int ReleaseId);

    private async Task<SeededRelease> SeedAsync()
    {
        SeededRelease seeded = null;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var environment = await builder.CreateEnvironmentAsync($"Delete release {suffix}");
            var variableSet = await builder.CreateVariableSetAsync();
            var project = await builder.CreateProjectAsync(variableSet.Id);
            var channel = await repository.FirstOrDefaultAsync<Channel>(c => c.ProjectId == project.Id && c.IsDefault);
            var release = await builder.CreateReleaseAsync(project.Id, channel.Id, $"1.0.{suffix}");

            await repository.InsertAllAsync(Enumerable.Range(1, SelectedPackages).Select(i => new ReleaseSelectedPackage
            {
                ReleaseId = release.Id, FeedId = 1, ActionName = $"Deploy {i}", Version = "1.0.0"
            }));

            await unitOfWork.SaveChangesAsync();

            seeded = new SeededRelease(project.Id, channel.Id, environment.Id, release.Id);
        });

        return seeded;
    }

    private Task DeployAsync(SeededRelease seeded) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var builder = new TestDataBuilder(repository, unitOfWork);
        var task = await builder.CreateServerTaskAsync("Failed");

        await builder.CreateDeploymentAsync(seeded.ProjectId, seeded.EnvironmentId, seeded.ReleaseId, task.Id, seeded.ChannelId);
    });

    private async Task<DeleteReleaseCommand> ConfirmAsync(int releaseId)
    {
        var detail = new ReleaseDetailDto { Id = releaseId, SpaceId = SpaceId };
        await Run<IReleaseDataProvider>(async provider =>
        {
            detail.ProjectId = (await provider.GetReleaseByIdAsync(releaseId)).ProjectId;
            await provider.PopulateDeploymentSummaryAsync(detail, CancellationToken.None);
        });
        return new DeleteReleaseCommand
        {
            ReleaseId = releaseId, SpaceId = SpaceId, DeleteDeployments = true,
            ExpectedDeploymentCount = detail.DeploymentCount, ExpectedDeploymentVersion = detail.DeploymentVersion
        };
    }

    private async Task DeleteAsync(int releaseId, bool cascade = false, int? count = null)
    {
        var command = cascade ? await ConfirmAsync(releaseId) : new DeleteReleaseCommand { SpaceId = SpaceId, ReleaseId = releaseId };
        if (count.HasValue) command.ExpectedDeploymentCount = count;
        await Run<IReleaseService>(release => release.DeleteReleaseAsync(command));
    }

    [Fact]
    public async Task Cascade_EqualCountReplacement_RefusesStaleConfirmation()
    {
        var seed = await SeedAsync();
        await DeployAsync(seed);
        var command = await ConfirmAsync(seed.ReleaseId);
        await Run<IRepository>(repo => repo.ExecuteDeleteAsync<Deployment>(d => d.ReleaseId == seed.ReleaseId, CancellationToken.None));
        await DeployAsync(seed);

        var error = await Should.ThrowAsync<ReleaseHasDeploymentsException>(() => Run<IReleaseService>(s => s.DeleteReleaseAsync(command)));
        error.Message.ShouldContain("history changed");
        (await ReleaseExistsAsync(seed.ReleaseId)).ShouldBeTrue();
        (await DeletionEventsAsync(seed.ReleaseId)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Deployment", "Created", true)]
    [InlineData("ServerTask", "Created", true)]
    [InlineData("Release", "Created", true)]
    [InlineData("Release", "Reused", false)]
    public async Task Cascade_ProtectsImportedHistory_OnlyForCreatedMappings(string kind, string outcome, bool protectedHistory)
    {
        var seed = await SeedAsync();
        await DeployAsync(seed);
        var deployment = await Run<IRepository, Deployment>(r => r.QueryNoTracking<Deployment>(d => d.ReleaseId == seed.ReleaseId).SingleAsync());
        var deploymentId = deployment.Id;
        var target = kind switch { "Release" => seed.ReleaseId, "ServerTask" => deployment.TaskId.Value, _ => deploymentId };
        await Run<IOctopusImportSourceMapDataProvider>(provider => provider.UpsertAsync(
            [new OctopusImportSourceMapRow(SpaceId, kind, $"{kind}s-{Guid.NewGuid():D}", target, outcome)], Guid.NewGuid(), CancellationToken.None));

        if (protectedHistory)
        {
            var error = await Should.ThrowAsync<ReleaseHasDeploymentsException>(() => DeleteAsync(seed.ReleaseId, true));
            error.Message.ShouldContain("Octopus");
            (await DeletionEventsAsync(seed.ReleaseId)).ShouldBeEmpty();
        }
        else await DeleteAsync(seed.ReleaseId, true);

        (await ReleaseExistsAsync(seed.ReleaseId)).ShouldBe(protectedHistory);
        (await Run<IRepository, bool>(r => r.QueryNoTracking<Deployment>(d => d.Id == deploymentId).AnyAsync())).ShouldBe(protectedHistory);
    }

    [Fact]
    public async Task ImportedUndeployedRelease_ShowsOrigin_AndPreservesOrdinaryDelete()
    {
        var seed = await SeedAsync();
        await Run<IOctopusImportSourceMapDataProvider>(provider => provider.UpsertAsync(
            [new OctopusImportSourceMapRow(SpaceId, "Release", $"Releases-{Guid.NewGuid():D}", seed.ReleaseId, "Created")], Guid.NewGuid(), CancellationToken.None));
        var detail = new ReleaseDetailDto { Id = seed.ReleaseId, SpaceId = SpaceId, ProjectId = seed.ProjectId };
        await Run<IReleaseDataProvider>(provider => provider.PopulateDeploymentSummaryAsync(detail, CancellationToken.None));
        detail.IsImportedRelease.ShouldBe(true);
        detail.CanDelete.ShouldBe(true);
        await DeleteAsync(seed.ReleaseId);
        (await ReleaseExistsAsync(seed.ReleaseId)).ShouldBeFalse();
    }

    [Fact]
    public async Task Cascade_SuccessWithoutCompletion_IsBlockedInPreviewAndDelete()
    {
        var seed = await SeedAsync();
        await Run<IRepository, IUnitOfWork>(async (repository, work) =>
        {
            var builder = new TestDataBuilder(repository, work);
            var task = await builder.CreateServerTaskAsync("Success");
            await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, seed.ReleaseId, task.Id, seed.ChannelId);
        });
        var detail = new ReleaseDetailDto { Id = seed.ReleaseId, SpaceId = SpaceId, ProjectId = seed.ProjectId };
        await Run<IReleaseDataProvider>(provider => provider.PopulateDeploymentSummaryAsync(detail, CancellationToken.None));
        detail.CanDelete.ShouldBe(false);
        detail.DeletionBlockedReason.ShouldContain("completion record");
        var error = await Should.ThrowAsync<ReleaseHasDeploymentsException>(() => DeleteAsync(seed.ReleaseId, true));
        error.Message.ShouldBe(detail.DeletionBlockedReason);
        (await ReleaseExistsAsync(seed.ReleaseId)).ShouldBeTrue();
    }

    [Fact]
    public async Task Cascade_MissingTask_FailsClosed()
    {
        var seed = await SeedAsync();
        await DeployAsync(seed);
        await Run<IRepository>(repo => repo.ExecuteUpdateAsync<Deployment>(d => d.ReleaseId == seed.ReleaseId, update => update.SetProperty(d => d.TaskId, (int?)null), CancellationToken.None));
        var error = await Should.ThrowAsync<ReleaseHasDeploymentsException>(() => DeleteAsync(seed.ReleaseId, true));
        error.Message.ShouldContain("missing");
        (await ReleaseExistsAsync(seed.ReleaseId)).ShouldBeTrue();
    }

    private Task<bool> ReleaseExistsAsync(int releaseId) => Run<IRepository, bool>(repository => repository.QueryNoTracking<ReleaseEntity>(r => r.Id == releaseId).AnyAsync());

    private Task<int> SelectedPackageCountAsync(int releaseId) => Run<IRepository, int>(repository => repository.QueryNoTracking<ReleaseSelectedPackage>(p => p.ReleaseId == releaseId).CountAsync());

    private Task<List<Event>> DeletionEventsAsync(int releaseId) => Run<IRepository, List<Event>>(repository => repository.QueryNoTracking<Event>(e => e.Category == EventCategory.DocumentDeleted && e.ReleaseId == releaseId).ToListAsync());

    [Fact]
    public async Task Cascade_FailedDeployment_RemovesChildrenAndOrphans_PreservesAuditAndSharedSnapshot()
    {
        var seed = await SeedAsync();
        var taskId = 0;
        await Run<IRepository, IUnitOfWork>(async (repo, work) =>
        {
            var builder = new TestDataBuilder(repo, work);
            var other = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "2.0.0");
            var task = await builder.CreateServerTaskAsync("Failed");
            taskId = task.Id;
            var deployment = await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, seed.ReleaseId, taskId, seed.ChannelId);
            await builder.CreateDeploymentCompletionAsync(deployment.Id, "Failed");
            var process = new DeploymentProcessSnapshot { SnapshotData = [1], ContentHash = "process" };
            var variables = new VariableSetSnapshot { SnapshotData = [1], ContentHash = "variables" };
            await repo.InsertAsync(process);
            await repo.InsertAsync(variables);
            await repo.InsertAsync(new Event { Category = EventCategory.DeploymentFailed, ServerTaskId = taskId, ReleaseId = seed.ReleaseId, SpaceId = SpaceId, Occurred = DateTimeOffset.UtcNow });
            await repo.InsertAsync(new ActivityLog { ServerTaskId = taskId, Name = "root", NodeType = DeploymentActivityLogNodeType.Task, Category = DeploymentActivityLogCategory.Info, Status = DeploymentActivityLogNodeStatus.Success, StartedAt = DateTimeOffset.UtcNow });
            await repo.InsertAsync(new ServerTaskLog { ServerTaskId = taskId, MessageText = "log", Source = "test", OccurredAt = DateTimeOffset.UtcNow, Category = ServerTaskLogCategory.Info });
            await repo.InsertAsync(new DeploymentExecutionCheckpoint { ServerTaskId = taskId, DeploymentId = deployment.Id, OutputVariablesJson = "{}" });
            await repo.InsertAsync(new DeploymentInterruption
            {
                ServerTaskId = taskId, DeploymentId = deployment.Id, StepName = "step", ActionName = "action", MachineName = "machine",
                ErrorMessage = "", FormJson = "{}", SubmittedValuesJson = "{}", ResponsibleUserId = "", ResponsibleTeamIds = "", Resolution = "", SpaceId = SpaceId
            });
            await work.SaveChangesAsync();
            await repo.ExecuteUpdateAsync<Deployment>(d => d.Id == deployment.Id, x => x.SetProperty(d => d.ProcessSnapshotId, process.Id), CancellationToken.None);
            await repo.ExecuteUpdateAsync<ReleaseEntity>(r => r.Id == seed.ReleaseId || r.Id == other.Id, x => x.SetProperty(r => r.ProjectVariableSetSnapshotId, variables.Id), CancellationToken.None);
        });

        await DeleteAsync(seed.ReleaseId, true);
        await Run<IRepository, IUnitOfWork>(async (repo, _) =>
        {
            (await repo.QueryNoTracking<Event>(e => e.ServerTaskId == taskId && e.Category == EventCategory.DeploymentFailed).AnyAsync()).ShouldBeTrue();
            (await repo.QueryNoTracking<Deployment>().AnyAsync()).ShouldBeFalse();
            (await repo.QueryNoTracking<DeploymentCompletion>().AnyAsync()).ShouldBeFalse();
            (await repo.QueryNoTracking<ServerTask>(t => t.Id == taskId).AnyAsync()).ShouldBeFalse();
            (await repo.QueryNoTracking<ActivityLog>().AnyAsync()).ShouldBeFalse();
            (await repo.QueryNoTracking<ServerTaskLog>().AnyAsync()).ShouldBeFalse();
            (await repo.QueryNoTracking<DeploymentExecutionCheckpoint>().AnyAsync()).ShouldBeFalse();
            (await repo.QueryNoTracking<DeploymentInterruption>().AnyAsync()).ShouldBeFalse();
            (await repo.QueryNoTracking<DeploymentProcessSnapshot>().AnyAsync()).ShouldBeFalse();
            (await repo.QueryNoTracking<VariableSetSnapshot>().AnyAsync()).ShouldBeTrue();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_WhenAuditInsertFails_RollsBackEverything(bool cascade)
    {
        var seed = await SeedAsync();
        if (cascade) await DeployAsync(seed);

        var command = cascade ? await ConfirmAsync(seed.ReleaseId) : new DeleteReleaseCommand { SpaceId = SpaceId, ReleaseId = seed.ReleaseId };
        await Run<IRepository, IUnitOfWork, IReleaseService>(async (repo, work, service) =>
        {
            // NOT VALID leaves the seed events intact but rejects new inserts for this release.
            await repo.Database.ExecuteSqlRawAsync("ALTER TABLE event ADD CONSTRAINT reject_delete_audit CHECK (release_id IS NULL) NOT VALID");
            try
            {
                var failure = await Should.ThrowAsync<DbUpdateException>(() => service.DeleteReleaseAsync(command));
                failure.InnerException.Message.ShouldContain("reject_delete_audit");
                (await ReleaseExistsAsync(seed.ReleaseId)).ShouldBeTrue();
                (await SelectedPackageCountAsync(seed.ReleaseId)).ShouldBe(SelectedPackages);
                (await DeletionEventsAsync(seed.ReleaseId)).ShouldBeEmpty();
                if (cascade)
                {
                    var deployment = await repo.QueryNoTracking<Deployment>(d => d.ReleaseId == seed.ReleaseId).SingleAsync();
                    (await repo.QueryNoTracking<ServerTask>(t => t.Id == deployment.TaskId).AnyAsync()).ShouldBeTrue();
                }
            }
            finally
            {
                await repo.Database.ExecuteSqlRawAsync("ALTER TABLE event DROP CONSTRAINT reject_delete_audit");
            }

            // An unrelated save after rollback must not replay the staged delete or its event.
            await work.SaveChangesAsync();
            (await ReleaseExistsAsync(seed.ReleaseId)).ShouldBeTrue();
            (await DeletionEventsAsync(seed.ReleaseId)).ShouldBeEmpty();
        });
    }

    [Fact]
    public async Task Cascade_WhenReleaseDeleteFails_RollsBackChildDeletes()
    {
        var seed = await SeedAsync();
        await DeployAsync(seed);
        await Run<IRepository, IUnitOfWork>(async (repo, _) =>
        {
            await repo.Database.ExecuteSqlRawAsync("CREATE TABLE release_delete_guard (id int REFERENCES release(id))");
            try
            {
                await repo.Database.ExecuteSqlAsync($"INSERT INTO release_delete_guard VALUES ({seed.ReleaseId})");
                await Should.ThrowAsync<DbUpdateException>(() => DeleteAsync(seed.ReleaseId, true));
                (await repo.QueryNoTracking<Deployment>(d => d.ReleaseId == seed.ReleaseId).AnyAsync()).ShouldBeTrue();
                (await SelectedPackageCountAsync(seed.ReleaseId)).ShouldBe(SelectedPackages);
                (await DeletionEventsAsync(seed.ReleaseId)).ShouldBeEmpty();
            }
            finally
            {
                await repo.Database.ExecuteSqlRawAsync("DROP TABLE release_delete_guard");
            }
        });
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Executing")]
    [InlineData("Cancelling")]
    [InlineData("Paused")]
    public async Task Cascade_RejectsActiveTask(string state)
    {
        var seed = await SeedAsync();
        await Run<IRepository, IUnitOfWork>(async (repository, work) =>
        {
            var builder = new TestDataBuilder(repository, work);
            var task = await builder.CreateServerTaskAsync(state);
            await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, seed.ReleaseId, task.Id, seed.ChannelId);
        });
        var error = await Should.ThrowAsync<ReleaseHasDeploymentsException>(() => DeleteAsync(seed.ReleaseId, true));
        error.Message.ShouldContain(state);
        (await SelectedPackageCountAsync(seed.ReleaseId)).ShouldBe(SelectedPackages);
    }

    [Fact]
    public async Task Cascade_ProtectsLatestSuccessInEachEnvironment_ThenRemovesOnlySupersededHistory()
    {
        var seed = await SeedAsync();
        var second = 0;
        var newer = 0;
        async Task Complete(int environment, int release, int minutes, string state = "Success")
        {
            await Run<IRepository, IUnitOfWork>(async (repository, work) =>
            {
                var builder = new TestDataBuilder(repository, work);
                var task = await builder.CreateServerTaskAsync(state);
                var deployment = await builder.CreateDeploymentAsync(seed.ProjectId, environment, release, task.Id, seed.ChannelId);
                await builder.CreateDeploymentCompletionAsync(deployment.Id, state, DateTimeOffset.UtcNow.AddMinutes(minutes));
            });
        }

        await Run<IRepository, IUnitOfWork>(async (repository, work) =>
        {
            var builder = new TestDataBuilder(repository, work);
            var lifecycle = await builder.CreateLifecycleAsync();
            await builder.CreateLifecyclePhaseAsync(lifecycle.Id, seed.EnvironmentId);
            await repository.ExecuteUpdateAsync<ProjectEntity>(p => p.Id == seed.ProjectId, x => x.SetProperty(p => p.LifecycleId, lifecycle.Id), CancellationToken.None);
            second = (await builder.CreateEnvironmentAsync("Other")).Id;
            newer = (await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "2.0.0")).Id;
        });
        await Complete(seed.EnvironmentId, seed.ReleaseId, -10);
        await Complete(second, seed.ReleaseId, -9);
        await Complete(seed.EnvironmentId, newer, -8);
        await Complete(second, newer, -7, "Failed");
        var conflict = await Should.ThrowAsync<ReleaseHasDeploymentsException>(() => DeleteAsync(seed.ReleaseId, true));
        conflict.Message.ShouldContain("still in use");
        await Run<IReleaseService>(async service =>
        {
            var list = await service.GetReleasesAsync(new GetReleasesRequest { ProjectId = seed.ProjectId });
            list.Data.CurrentDeployedReleaseIds.Order().ShouldBe(new[] { seed.ReleaseId, newer }.Order());
        });
        await Complete(second, newer, -6);
        await Run<IReleaseService>(async service =>
        {
            var list = await service.GetReleasesAsync(new GetReleasesRequest { ProjectId = seed.ProjectId });
            list.Data.CurrentDeployedReleaseIds.ShouldBe([newer]);
        });
        await Should.ThrowAsync<ReleaseHasDeploymentsException>(() => DeleteAsync(seed.ReleaseId, true, 1));
        var deletedIds = await Run<IRepository, List<int>>(repo => repo.QueryNoTracking<Deployment>(d => d.ReleaseId == seed.ReleaseId)
            .OrderBy(d => d.Id).Select(d => d.Id).ToListAsync());
        await DeleteAsync(seed.ReleaseId, true, 2);
        await Run<IProjectService>(async service =>
        {
            var summary = await service.GetProjectSummariesAsync(new GetProjectSummariesRequest { SpaceId = SpaceId, ProjectIds = [seed.ProjectId] }, CancellationToken.None);
            summary.Data.Items.Count.ShouldBe(2);
            summary.Data.Items.All(item => item.ReleaseVersion == "2.0.0").ShouldBeTrue();
        });
        await Run<IRollbackService>(async service =>
        {
            (await service.GetRollbackTargetAsync(seed.ProjectId, seed.EnvironmentId, CancellationToken.None)).ShouldBeNull();
        });
        await Run<IReleaseService>(async service =>
        {
            var progress = await service.GetReleaseProgressionAsync(new GetReleaseProgressionRequest { ReleaseId = newer });
            progress.Data.Phases.ShouldHaveSingleItem().IsComplete.ShouldBeTrue();
        });
        (await ReleaseExistsAsync(seed.ReleaseId)).ShouldBeFalse();
        (await ReleaseExistsAsync(newer)).ShouldBeTrue();
        (await SelectedPackageCountAsync(seed.ReleaseId)).ShouldBe(0);
        var audit = (await DeletionEventsAsync(seed.ReleaseId)).ShouldHaveSingleItem();
        var changes = System.Text.Json.JsonDocument.Parse(audit.ReferencesJson).RootElement.GetProperty("Changes")
            .EnumerateArray().ToDictionary(c => c.GetProperty("Field").GetString(), c => c.GetProperty("OldValue").GetString());
        changes["DeploymentCount"].ShouldBe("2");
        changes["DeploymentIds"].ShouldBe(string.Join(",", deletedIds));
        changes["EnvironmentIds"].ShouldBe(string.Join(",", new[] { seed.EnvironmentId, second }.Order()));
        audit.Username.ShouldNotBeNullOrWhiteSpace();
        audit.Occurred.ShouldNotBe(default);
        await Run<IRepository, IUnitOfWork>(async (repository, _) =>
        {
            (await repository.QueryNoTracking<Deployment>().CountAsync()).ShouldBe(3);
            (await repository.QueryNoTracking<DeploymentCompletion>().CountAsync()).ShouldBe(3);
            (await repository.QueryNoTracking<ServerTask>().CountAsync()).ShouldBe(3);
        });
    }

    [Fact]
    public async Task DeployedRelease_IsRefused_AndKeepsTheReleaseAndItsSelectedPackages_WithoutAnAuditEvent()
    {
        var seeded = await SeedAsync();

        await DeployAsync(seeded);

        var error = await Should.ThrowAsync<ReleaseHasDeploymentsException>(() => DeleteAsync(seeded.ReleaseId));

        error.ReleaseId.ShouldBe(seeded.ReleaseId);
        error.Message.ShouldContain("cannot be deleted manually");
        (await ReleaseExistsAsync(seeded.ReleaseId)).ShouldBeTrue();
        (await SelectedPackageCountAsync(seeded.ReleaseId)).ShouldBe(SelectedPackages);
        (await DeletionEventsAsync(seeded.ReleaseId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task UndeployedRelease_IsDeleted_WithItsSelectedPackages_AndLeavesADocumentDeletedEvent()
    {
        var seeded = await SeedAsync();

        await DeleteAsync(seeded.ReleaseId);

        (await ReleaseExistsAsync(seeded.ReleaseId)).ShouldBeFalse();
        (await SelectedPackageCountAsync(seeded.ReleaseId)).ShouldBe(0);

        var deleted = (await DeletionEventsAsync(seeded.ReleaseId)).ShouldHaveSingleItem();

        deleted.SpaceId.ShouldBe(SpaceId);
        deleted.ProjectId.ShouldBe(seeded.ProjectId);
        deleted.ReferencesJson.ShouldContain("Release");
        deleted.ReferencesJson.ShouldContain(seeded.ReleaseId.ToString());
    }

    // Observe actual waiters, not elapsed time: both deletes must have passed the initial existence check.
    private static async Task WaitForReleaseLocksAsync(IRepository repository, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await repository.Database.SqlQuery<int>($"""
                   SELECT count(DISTINCT pid)::int AS "Value" FROM pg_locks
                   WHERE database = (SELECT oid FROM pg_database WHERE datname = current_database())
                     AND relation = 'release'::regclass AND mode = 'RowShareLock'
                     AND cardinality(pg_blocking_pids(pid)) > 0
                   """).SingleAsync(timeout.Token) < count)
            await Task.Delay(20, timeout.Token);
    }

    [Fact]
    public async Task SnapshotRefreshWhileDeleteWaits_UsesLockedSnapshotAndVersion()
    {
        var seed = await SeedAsync();
        var snapshot = new VariableSetSnapshot { SnapshotData = [1], ContentHash = "locked" };
        await Run<IRepository, IUnitOfWork>(async (repository, work) =>
        {
            await using var gate = await repository.Database.BeginTransactionAsync();
            await repository.InsertAsync(snapshot);
            await work.SaveChangesAsync();
            await repository.ExecuteUpdateAsync<ReleaseEntity>(r => r.Id == seed.ReleaseId,
                update => update.SetProperty(r => r.Version, "locked-version").SetProperty(r => r.ProjectVariableSetSnapshotId, snapshot.Id), CancellationToken.None);
            var delete = DeleteAsync(seed.ReleaseId);
            await WaitForReleaseLocksAsync(repository, 1);
            await gate.CommitAsync();
            await delete;
        });
        (await Run<IRepository, bool>(repo => repo.AnyAsync<VariableSetSnapshot>(s => s.Id == snapshot.Id))).ShouldBeFalse();
        (await DeletionEventsAsync(seed.ReleaseId)).Single().ReferencesJson.ShouldContain("locked-version");
    }

    [Fact]
    public async Task Cascade_CancelledWhileWaitingForReleaseLock_LeavesHistoryIntact()
    {
        var seed = await SeedAsync();
        await DeployAsync(seed);
        var command = await ConfirmAsync(seed.ReleaseId);
        await Run<IRepository>(async repository =>
        {
            await using var gate = await repository.Database.BeginTransactionAsync();
            await repository.SqlQueryRawAsync<int>("SELECT 1 FROM release WHERE id = {0} FOR SHARE", seed.ReleaseId);
            using var cancellation = new CancellationTokenSource();
            var delete = Record.ExceptionAsync(() => Run<IReleaseService>(s => s.DeleteReleaseAsync(command, cancellation.Token)));
            await WaitForReleaseLocksAsync(repository, 1);
            cancellation.Cancel();
            (await delete.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeAssignableTo<OperationCanceledException>();
            await gate.CommitAsync();
        });

        (await ReleaseExistsAsync(seed.ReleaseId)).ShouldBeTrue();
        (await ConfirmAsync(seed.ReleaseId)).ExpectedDeploymentCount.ShouldBe(1);
        (await DeletionEventsAsync(seed.ReleaseId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ConcurrentDeletes_OneSucceeds_OneFindsNothing_AndOnlyOneDeletionIsAudited()
    {
        var seeded = await SeedAsync();
        await Run<IRepository>(async repository =>
        {
            await using var gate = await repository.Database.BeginTransactionAsync();
            await repository.SqlQueryRawAsync<int>("SELECT 1 FROM release WHERE id = {0} FOR SHARE", seeded.ReleaseId);

            var first = Record.ExceptionAsync(() => DeleteAsync(seeded.ReleaseId));
            var second = Record.ExceptionAsync(() => DeleteAsync(seeded.ReleaseId));
            await WaitForReleaseLocksAsync(repository, 2);
            await gate.CommitAsync();

            var results = await Task.WhenAll(first, second);
            results.Count(error => error == null).ShouldBe(1);
            results.Single(error => error != null).ShouldBeOfType<ReleaseNotFoundException>();
        });

        (await DeletionEventsAsync(seeded.ReleaseId)).ShouldHaveSingleItem();
        (await SelectedPackageCountAsync(seeded.ReleaseId)).ShouldBe(0);
    }

    private static Task AddDeploymentAsync(IDeploymentDataProvider provider, SeededRelease seeded) =>
        provider.AddDeploymentWithTaskAsync(new Deployment
        {
            Name = "Concurrent deployment", SpaceId = SpaceId, ProjectId = seeded.ProjectId, EnvironmentId = seeded.EnvironmentId,
            ReleaseId = seeded.ReleaseId, ChannelId = seeded.ChannelId, Json = "{}", CreatedDate = DateTimeOffset.UtcNow
        }, new ServerTask
        {
            Name = "Deploy", Description = "Concurrent deployment", State = "Pending", ServerTaskType = "Deploy",
            BusinessProcessState = "Queued", ConcurrencyTag = "deploy", SpaceId = SpaceId, ProjectId = seeded.ProjectId,
            EnvironmentId = seeded.EnvironmentId, QueueTime = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow
        });

    [Fact]
    public async Task DeploymentCommitsWhileDeleteWaits_DeleteRechecksHistoryAndRefuses()
    {
        var seeded = await SeedAsync();
        await Run<IRepository, IDeploymentDataProvider>(async (repository, provider) =>
        {
            await using var transaction = await repository.Database.BeginTransactionAsync();
            await AddDeploymentAsync(provider, seeded);
            var delete = Record.ExceptionAsync(() => DeleteAsync(seeded.ReleaseId));
            await WaitForReleaseLocksAsync(repository, 1);
            await transaction.CommitAsync();
            (await delete).ShouldBeOfType<ReleaseHasDeploymentsException>();
        });

        (await ReleaseExistsAsync(seeded.ReleaseId)).ShouldBeTrue();
        (await DeletionEventsAsync(seeded.ReleaseId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task DeleteCommitsWhileDeploymentWaits_NoOrphanTaskOrDeploymentIsWritten()
    {
        var seeded = await SeedAsync();
        await Run<IRepository>(async repository =>
        {
            await using var transaction = await repository.Database.BeginTransactionAsync();
            await repository.ExecuteDeleteAsync<ReleaseEntity>(r => r.Id == seeded.ReleaseId, CancellationToken.None);
            var create = Record.ExceptionAsync(() => Run<IDeploymentDataProvider>(provider => AddDeploymentAsync(provider, seeded)));
            await WaitForReleaseLocksAsync(repository, 1);
            await transaction.CommitAsync();
            (await create).ShouldBeOfType<DeploymentEntityNotFoundException>();
            (await repository.QueryNoTracking<Deployment>(d => d.ReleaseId == seeded.ReleaseId).AnyAsync()).ShouldBeFalse();
            (await repository.QueryNoTracking<ServerTask>(t => t.ProjectId == seeded.ProjectId).AnyAsync()).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task AlreadyDeletedRelease_AnswersNotFound()
    {
        var seeded = await SeedAsync();

        await DeleteAsync(seeded.ReleaseId);

        await Should.ThrowAsync<ReleaseNotFoundException>(() => DeleteAsync(seeded.ReleaseId));

        (await DeletionEventsAsync(seeded.ReleaseId)).ShouldHaveSingleItem();
    }
}
