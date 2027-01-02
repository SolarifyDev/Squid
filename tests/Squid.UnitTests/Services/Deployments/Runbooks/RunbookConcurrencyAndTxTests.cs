using System.Data;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.DeploymentCompletions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.ProjectGroup;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Teams;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Deployments.Snapshots;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookConcurrencyAndTxTests
{
    [Fact]
    public async Task GenericDataProvider_NestedExplicitIsolationLevel_ThrowsInsteadOfSilentlyDowngrading()
    {
        var dbContext = new Mock<DbContext>();
        var database = new Mock<DatabaseFacade>(dbContext.Object);
        database.SetupGet(d => d.CurrentTransaction).Returns(Mock.Of<IDbContextTransaction>());

        var repository = new Mock<IRepository>();
        repository.SetupGet(r => r.Database).Returns(database.Object);
        var unitOfWork = new Mock<IUnitOfWork>();

        var provider = new GenericDataProvider(repository.Object, unitOfWork.Object);
        var actionInvoked = false;

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            provider.ExecuteInTransactionAsync(_ =>
            {
                actionInvoked = true;
                return Task.FromResult(1);
            }, IsolationLevel.RepeatableRead));

        ex.Message.ShouldContain("RepeatableRead");
        actionInvoked.ShouldBeFalse();
        unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GenericDataProvider_NestedUnspecifiedIsolationLevel_ReusesAmbientTransaction()
    {
        var dbContext = new Mock<DbContext>();
        var database = new Mock<DatabaseFacade>(dbContext.Object);
        database.SetupGet(d => d.CurrentTransaction).Returns(Mock.Of<IDbContextTransaction>());

        var repository = new Mock<IRepository>();
        repository.SetupGet(r => r.Database).Returns(database.Object);
        var unitOfWork = new Mock<IUnitOfWork>();

        var provider = new GenericDataProvider(repository.Object, unitOfWork.Object);

        var result = await provider.ExecuteInTransactionAsync(
            _ => Task.FromResult(42),
            IsolationLevel.Unspecified);

        result.ShouldBe(42);
        unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunbookPublicationDataProvider_PublishAsync_UsesRepeatableReadViaGenericDataProvider()
    {
        var runbook = new Runbook { Id = 11, ProjectId = 22, SpaceId = 1, Name = "Deploy", ProcessId = 33, VariableSetId = 44 };
        var repository = new Mock<IRepository>();
        repository.Setup(r => r.Query<Runbook>(It.IsAny<Expression<Func<Runbook, bool>>>()))
            .Returns(new[] { runbook }.AsQueryable().BuildMock());
        repository.Setup(r => r.QueryNoTracking<RunbookSnapshot>(It.IsAny<Expression<Func<RunbookSnapshot, bool>>>()))
            .Returns(Array.Empty<RunbookSnapshot>().AsQueryable().BuildMock());
        repository.Setup(r => r.InsertAsync(It.IsAny<RunbookSnapshot>(), It.IsAny<CancellationToken>()))
            .Callback<RunbookSnapshot, CancellationToken>((snap, _) => snap.Id = 55)
            .Returns(Task.CompletedTask);

        var unitOfWork = new Mock<IUnitOfWork>();
        var snapshotService = new Mock<IDeploymentSnapshotService>();
        snapshotService.Setup(s => s.CaptureRunbookDraftAsync(runbook, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentProcessSnapshotDataDto
            {
                StepSnapshots =
                [
                    new DeploymentStepSnapshotDataDto
                    {
                        Name = "Run script",
                        StepType = "Action",
                        ActionSnapshots =
                        [
                            new DeploymentActionSnapshotDataDto
                            {
                                Name = "Echo",
                                ActionType = "Squid.Script",
                                Properties = new Dictionary<string, string>
                                {
                                    ["Squid.Action.Script.ScriptSource"] = "Inline",
                                    ["Squid.Action.Script.Syntax"] = "Bash",
                                    ["Squid.Action.Script.ScriptBody"] = "echo ok"
                                }
                            }
                        ]
                    }
                ]
            });

        IsolationLevel? capturedIsolation = null;
        var genericDataProvider = new Mock<IGenericDataProvider>();
        genericDataProvider
            .Setup(g => g.ExecuteInTransactionAsync(
                It.IsAny<Func<CancellationToken, Task<Squid.Message.Models.Deployments.Runbook.RunbookPublishedSnapshotDto>>>(),
                It.IsAny<IsolationLevel>(),
                It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<Squid.Message.Models.Deployments.Runbook.RunbookPublishedSnapshotDto>> action, IsolationLevel iso, CancellationToken ct) =>
            {
                capturedIsolation = iso;
                return action(ct);
            });

        var sut = new RunbookPublicationDataProvider(
            repository.Object,
            unitOfWork.Object,
            genericDataProvider.Object,
            snapshotService.Object);

        var published = await sut.PublishAsync(runbook.Id, runbook.ProjectId, runbook.SpaceId, publishedBy: 7, CancellationToken.None);

        capturedIsolation.ShouldBe(IsolationLevel.RepeatableRead);
        published.Id.ShouldBe(55);
        published.Version.ShouldBe(1);
        runbook.PublishedSnapshotId.ShouldBe(55);
    }

    [Fact]
    public async Task RunbookPublicationDataProvider_PublishAsync_MapsSerializationRaceToPublishConflict()
    {
        var genericDataProvider = new Mock<IGenericDataProvider>();
        genericDataProvider
            .Setup(g => g.ExecuteInTransactionAsync(
                It.IsAny<Func<CancellationToken, Task<Squid.Message.Models.Deployments.Runbook.RunbookPublishedSnapshotDto>>>(),
                IsolationLevel.RepeatableRead,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PostgresException("could not serialize access", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure));

        var sut = new RunbookPublicationDataProvider(
            Mock.Of<IRepository>(),
            Mock.Of<IUnitOfWork>(),
            genericDataProvider.Object,
            Mock.Of<IDeploymentSnapshotService>());

        var conflict = await Should.ThrowAsync<RunbookConflictException>(() =>
            sut.PublishAsync(1, 2, 1, 7, CancellationToken.None));

        conflict.Code.ShouldBe("runbook.publish_conflict");
    }

    [Fact]
    public async Task ProjectService_DeleteProjectsAsync_ExecutesCheckAndDeleteInsideTransactionEvenWithoutOwnedRunbooks()
    {
        var project = new SquidProject { Id = 10, SpaceId = 1, Name = "P1" };
        var projectDataProvider = new Mock<IProjectDataProvider>();
        var txStarted = false;
        var queriedInsideTx = false;
        var deletedInsideTx = false;

        projectDataProvider.Setup(p => p.GetProjectsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                queriedInsideTx = txStarted;
                return [project];
            });
        projectDataProvider.Setup(p => p.DeleteProjectsAsync(It.IsAny<List<SquidProject>>(), true, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                deletedInsideTx = txStarted;
                return Task.CompletedTask;
            });

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<Runbook>(It.IsAny<Expression<Func<Runbook, bool>>>()))
            .Returns(Array.Empty<Runbook>().AsQueryable().BuildMock());

        var genericDataProvider = new Mock<IGenericDataProvider>();
        genericDataProvider.Setup(g => g.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Func<CancellationToken, Task> action, CancellationToken ct) =>
            {
                txStarted = true;
                await action(ct);
                txStarted = false;
            });

        var sut = new ProjectService(
            Mock.Of<IMapper>(),
            repository.Object,
            projectDataProvider.Object,
            Mock.Of<IVariableDataProvider>(),
            Mock.Of<IDeploymentProcessDataProvider>(),
            Mock.Of<IChannelDataProvider>(),
            Mock.Of<IProjectGroupDataProvider>(),
            Mock.Of<IEnvironmentDataProvider>(),
            Mock.Of<ILifeCycleDataProvider>(),
            Mock.Of<ILifecycleProgressionEvaluator>(),
            Mock.Of<ILifecycleResolver>(),
            Mock.Of<IDeploymentCompletionDataProvider>(),
            Mock.Of<IResourceScopeFilter>(),
            Mock.Of<ISpaceReferenceValidator>(),
            Mock.Of<IRoleGivingGuard>(),
            Mock.Of<IRoleGivingTransaction>(),
            Mock.Of<IReleaseDeployabilityReader>(),
            Mock.Of<IRunbookAggregateDataProvider>(),
            genericDataProvider.Object);

        var result = await sut.DeleteProjectsAsync(new DeleteProjectsCommand { Ids = [10, 99] }, CancellationToken.None);

        queriedInsideTx.ShouldBeTrue();
        deletedInsideTx.ShouldBeTrue();
        result.Data.FailIds.ShouldBe([99]);
    }

    [Fact]
    public async Task SpaceService_DeleteAsync_LoadsAndDeletesSpaceInsideTransactionWithMockedRepository()
    {
        var space = new Space { Id = 2, Name = "NonDefault" };
        var txStarted = false;
        var loadedInsideTx = false;
        var deletedInsideTx = false;

        var spaceDataProvider = new Mock<ISpaceDataProvider>();
        spaceDataProvider.Setup(s => s.GetByIdAsync(2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                loadedInsideTx = txStarted;
                return space;
            });
        spaceDataProvider.Setup(s => s.DeleteWithAsync(
                space,
                It.IsAny<Func<System.Data.Common.DbTransaction, CancellationToken, Task>>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                deletedInsideTx = txStarted;
                return Task.CompletedTask;
            });

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<RunbookRun>(It.IsAny<Expression<Func<RunbookRun, bool>>>()))
            .Returns(Array.Empty<RunbookRun>().AsQueryable().BuildMock());
        repository.Setup(r => r.QueryNoTracking<ServerTaskEntity>(It.IsAny<Expression<Func<ServerTaskEntity, bool>>>()))
            .Returns(Array.Empty<ServerTaskEntity>().AsQueryable().BuildMock());
        repository.Setup(r => r.QueryNoTracking<Runbook>(It.IsAny<Expression<Func<Runbook, bool>>>()))
            .Returns(Array.Empty<Runbook>().AsQueryable().BuildMock());
        repository.Setup(r => r.QueryNoTracking<ScopedUserRole>(It.IsAny<Expression<Func<ScopedUserRole, bool>>>()))
            .Returns(Array.Empty<ScopedUserRole>().AsQueryable().BuildMock());
        repository.Setup(r => r.QueryNoTracking<Team>(It.IsAny<Expression<Func<Team, bool>>>()))
            .Returns(Array.Empty<Team>().AsQueryable().BuildMock());

        var genericDataProvider = new Mock<IGenericDataProvider>();
        genericDataProvider.Setup(g => g.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Func<CancellationToken, Task> action, CancellationToken ct) =>
            {
                txStarted = true;
                await action(ct);
                txStarted = false;
            });

        var sut = new SpaceService(
            Mock.Of<IMapper>(),
            spaceDataProvider.Object,
            repository.Object,
            Mock.Of<ITeamDataProvider>(),
            Mock.Of<IScopedUserRoleDataProvider>(),
            Mock.Of<IUserRoleDataProvider>(),
            Mock.Of<IRoleGivingGuard>(),
            Mock.Of<IRoleGivingTransaction>(),
            Mock.Of<IBuiltInFeedProvisioner>(),
            Mock.Of<IDefaultMachinePolicyProvisioner>(),
            Mock.Of<Squid.Core.Services.Assistant.Conversations.IAssistantConversationStore>(),
            runbookAggregateDataProvider: Mock.Of<IRunbookAggregateDataProvider>(),
            genericDataProvider: genericDataProvider.Object);

        await sut.DeleteAsync(2);

        loadedInsideTx.ShouldBeTrue();
        deletedInsideTx.ShouldBeTrue();
    }

    [Fact]
    public async Task EnvironmentService_DeleteEnvironmentsAsync_RunsLookupCheckAndPruneInsideTransactionWithMockedRepository()
    {
        var envA = new DeploymentEnvironment { Id = 1, SpaceId = 1, Name = "Dev" };
        var runbook = new Runbook { Id = 5, SpaceId = 1, AllowedEnvironmentIds = [1, 2] };
        var txStarted = false;
        var loadedInsideTx = false;

        var envDataProvider = new Mock<IEnvironmentDataProvider>();
        envDataProvider.Setup(e => e.GetEnvironmentsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                loadedInsideTx = txStarted;
                return [envA];
            });

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<RunbookRun>(It.IsAny<Expression<Func<RunbookRun, bool>>>()))
            .Returns(Array.Empty<RunbookRun>().AsQueryable().BuildMock());
        repository.Setup(r => r.QueryNoTracking<ServerTaskEntity>(It.IsAny<Expression<Func<ServerTaskEntity, bool>>>()))
            .Returns(Array.Empty<ServerTaskEntity>().AsQueryable().BuildMock());
        repository.Setup(r => r.Query<Runbook>(It.IsAny<Expression<Func<Runbook, bool>>>()))
            .Returns(new[] { runbook }.AsQueryable().BuildMock());
        repository.Setup(r => r.Query<ProjectTrigger>(It.IsAny<Expression<Func<ProjectTrigger, bool>>>()))
            .Returns(Array.Empty<ProjectTrigger>().AsQueryable().BuildMock());

        var genericDataProvider = new Mock<IGenericDataProvider>();
        genericDataProvider.Setup(g => g.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Func<CancellationToken, Task> action, CancellationToken ct) =>
            {
                txStarted = true;
                await action(ct);
                txStarted = false;
            });

        var sut = new EnvironmentService(
            Mock.Of<IMapper>(),
            envDataProvider.Object,
            Mock.Of<IEventService>(),
            repository.Object,
            genericDataProvider.Object);

        var result = await sut.DeleteEnvironmentsAsync(new DeleteEnvironmentsCommand { Ids = [1] }, CancellationToken.None);

        loadedInsideTx.ShouldBeTrue();
        runbook.AllowedEnvironmentIds.ShouldBe([2]);
        result.Data.FailIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task RunbookRunDataProvider_CreateAsync_LocksEnvironmentBeforeRunbook()
    {
        var callOrder = new List<string>();
        var runbook = new Runbook
        {
            Id = 11,
            ProjectId = 22,
            SpaceId = 3,
            PublishedSnapshotId = 44,
            AllowedEnvironmentIds = []
        };
        var run = new RunbookRun
        {
            RunbookId = 11,
            ProjectId = 22,
            SpaceId = 3,
            SnapshotId = 44,
            EnvironmentId = 99,
            Task = new ServerTaskEntity { State = "Pending" }
        };

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<Runbook>(It.IsAny<Expression<Func<Runbook, bool>>>()))
            .Returns(new[] { runbook }.AsQueryable().BuildMock());
        repository.Setup(r => r.InsertAsync(run, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("insert_run"))
            .Returns(Task.CompletedTask);

        var transactions = new Mock<IGenericDataProvider>();
        transactions.Setup(t => t.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task<RunbookRun>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<RunbookRun>> action, CancellationToken ct) => action(ct));

        var history = new Mock<IRunbookHistoryDataProvider>();
        history.Setup(h => h.LockEnvironmentAsync(99, 3, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("lock_env"))
            .ReturnsAsync(true);
        history.Setup(h => h.LockRunbookForRunAsync(11, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("lock_runbook"))
            .ReturnsAsync(true);

        var sut = new RunbookRunDataProvider(repository.Object, transactions.Object, history.Object);

        var created = await sut.CreateAsync(run, CancellationToken.None);

        created.ShouldBeSameAs(run);
        callOrder.ShouldBe(["lock_env", "lock_runbook", "insert_run"]);
    }

    [Fact]
    public async Task RunbookRunDataProvider_CreateAsync_WhenEnvironmentDeletedConcurrently_ThrowsEnvironmentNotFoundWithoutInserting()
    {
        var runbook = new Runbook
        {
            Id = 11,
            ProjectId = 22,
            SpaceId = 3,
            PublishedSnapshotId = 44,
            AllowedEnvironmentIds = []
        };
        var run = new RunbookRun
        {
            RunbookId = 11,
            ProjectId = 22,
            SpaceId = 3,
            SnapshotId = 44,
            EnvironmentId = 99,
            Task = new ServerTaskEntity { State = "Pending" }
        };

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<Runbook>(It.IsAny<Expression<Func<Runbook, bool>>>()))
            .Returns(new[] { runbook }.AsQueryable().BuildMock());

        var transactions = new Mock<IGenericDataProvider>();
        transactions.Setup(t => t.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task<RunbookRun>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<RunbookRun>> action, CancellationToken ct) => action(ct));

        var history = new Mock<IRunbookHistoryDataProvider>();
        history.Setup(h => h.LockEnvironmentAsync(99, 3, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        history.Setup(h => h.LockRunbookForRunAsync(11, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var sut = new RunbookRunDataProvider(repository.Object, transactions.Object, history.Object);

        var ex = await Should.ThrowAsync<RunbookEntityNotFoundException>(() => sut.CreateAsync(run, CancellationToken.None));

        ex.Message.ShouldContain("Environment");
        repository.Verify(r => r.InsertAsync(It.IsAny<RunbookRun>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunbookRunDataProvider_CreateAsync_WhenAllowedEnvironmentsChangedConcurrently_ThrowsValidationException()
    {
        var runbook = new Runbook
        {
            Id = 11,
            ProjectId = 22,
            SpaceId = 3,
            PublishedSnapshotId = 44,
            AllowedEnvironmentIds = [100]
        };
        var run = new RunbookRun
        {
            RunbookId = 11,
            ProjectId = 22,
            SpaceId = 3,
            SnapshotId = 44,
            EnvironmentId = 99,
            Task = new ServerTaskEntity { State = "Pending" }
        };

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<Runbook>(It.IsAny<Expression<Func<Runbook, bool>>>()))
            .Returns(new[] { runbook }.AsQueryable().BuildMock());

        var transactions = new Mock<IGenericDataProvider>();
        transactions.Setup(t => t.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task<RunbookRun>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<RunbookRun>> action, CancellationToken ct) => action(ct));

        var history = new Mock<IRunbookHistoryDataProvider>();
        history.Setup(h => h.LockEnvironmentAsync(99, 3, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        history.Setup(h => h.LockRunbookForRunAsync(11, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var sut = new RunbookRunDataProvider(repository.Object, transactions.Object, history.Object);

        var ex = await Should.ThrowAsync<RunbookValidationException>(() => sut.CreateAsync(run, CancellationToken.None));

        ex.Code.ShouldBe("runbook.environment_not_allowed");
        repository.Verify(r => r.InsertAsync(It.IsAny<RunbookRun>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunbookService_UpdateRunbookAsync_LocksEnvironmentsBeforeRunbookInsideTransaction()
    {
        var callOrder = new List<string>();
        var runbook = new Runbook { Id = 42, ProjectId = 10, SpaceId = 1, Name = "Deploy", AllowedEnvironmentIds = [100] };

        var runbookDataProvider = new Mock<IRunbookDataProvider>();
        runbookDataProvider.Setup(r => r.GetRunbookByIdAndProjectForUpdateAsync(42, 10, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("load_runbook"))
            .ReturnsAsync(runbook);

        var aggregateDataProvider = new Mock<IRunbookAggregateDataProvider>();
        aggregateDataProvider.Setup(a => a.UpdateMetadataAsync(runbook, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("update_metadata"))
            .ReturnsAsync(runbook);

        var projectDataProvider = new Mock<IProjectDataProvider>();
        projectDataProvider.Setup(p => p.GetProjectByIdAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SquidProject { Id = 10, SpaceId = 1, ProjectGroupId = 3, Name = "Project" });

        var currentUser = new Mock<ICurrentUser>();
        currentUser.SetupGet(u => u.IsInternal).Returns(true);

        var genericDataProvider = new Mock<IGenericDataProvider>();
        genericDataProvider.Setup(g => g.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task<RunbookDto>>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Func<CancellationToken, Task<RunbookDto>> action, CancellationToken ct) =>
            {
                callOrder.Add("begin_tx");
                var res = await action(ct);
                callOrder.Add("commit_tx");
                return res;
            });

        var historyDataProvider = new Mock<IRunbookHistoryDataProvider>();
        historyDataProvider.Setup(h => h.LockEnvironmentsAsync(It.Is<int[]>(ids => ids.SequenceEqual(new[] { 100, 200 })), 1, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("lock_envs"))
            .ReturnsAsync([100, 200]);
        historyDataProvider.Setup(h => h.LockRunbookAsync(42, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("lock_runbook"))
            .ReturnsAsync(true);

        var sut = new RunbookService(
            runbookDataProvider.Object,
            aggregateDataProvider.Object,
            projectDataProvider.Object,
            Mock.Of<IAuthorizationService>(),
            currentUser.Object,
            Mock.Of<IRunbookPublicationDataProvider>(),
            Mock.Of<IEnvironmentDataProvider>(),
            Mock.Of<IMachineDataProvider>(),
            Mock.Of<IRunbookRunDataProvider>(),
            Mock.Of<Squid.Core.Services.Deployments.ServerTask.IServerTaskDataProvider>(),
            Mock.Of<ISquidBackgroundJobClient>(),
            genericDataProvider: genericDataProvider.Object,
            historyDataProvider: historyDataProvider.Object);

        var result = await sut.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = 42,
            ProjectId = 10,
            SpaceId = 1,
            Runbook = new UpdateRunbookModel
            {
                Name = "Deploy",
                AllowedEnvironmentIds = [200, 100, 200]
            }
        });

        result.AllowedEnvironmentIds.ShouldBe([100, 200]);
        callOrder.ShouldBe(["begin_tx", "lock_envs", "lock_runbook", "load_runbook", "update_metadata", "commit_tx"]);
    }

    [Fact]
    public async Task RunbookService_UpdateRunbookAsync_WhenLockedEnvironmentMissing_RejectsWithoutSaving()
    {
        var runbook = new Runbook { Id = 42, ProjectId = 10, SpaceId = 1, Name = "Deploy", AllowedEnvironmentIds = [100] };

        var runbookDataProvider = new Mock<IRunbookDataProvider>();
        runbookDataProvider.Setup(r => r.GetRunbookByIdAndProjectForUpdateAsync(42, 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(runbook);

        var aggregateDataProvider = new Mock<IRunbookAggregateDataProvider>();
        var projectDataProvider = new Mock<IProjectDataProvider>();
        projectDataProvider.Setup(p => p.GetProjectByIdAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SquidProject { Id = 10, SpaceId = 1, ProjectGroupId = 3, Name = "Project" });

        var currentUser = new Mock<ICurrentUser>();
        currentUser.SetupGet(u => u.IsInternal).Returns(true);

        var genericDataProvider = new Mock<IGenericDataProvider>();
        genericDataProvider.Setup(g => g.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task<RunbookDto>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<RunbookDto>> action, CancellationToken ct) => action(ct));

        var historyDataProvider = new Mock<IRunbookHistoryDataProvider>();
        historyDataProvider.Setup(h => h.LockEnvironmentsAsync(It.IsAny<int[]>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([100]);
        historyDataProvider.Setup(h => h.LockRunbookAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var sut = new RunbookService(
            runbookDataProvider.Object,
            aggregateDataProvider.Object,
            projectDataProvider.Object,
            Mock.Of<IAuthorizationService>(),
            currentUser.Object,
            Mock.Of<IRunbookPublicationDataProvider>(),
            Mock.Of<IEnvironmentDataProvider>(),
            Mock.Of<IMachineDataProvider>(),
            Mock.Of<IRunbookRunDataProvider>(),
            Mock.Of<Squid.Core.Services.Deployments.ServerTask.IServerTaskDataProvider>(),
            Mock.Of<ISquidBackgroundJobClient>(),
            genericDataProvider: genericDataProvider.Object,
            historyDataProvider: historyDataProvider.Object);

        var ex = await Should.ThrowAsync<RunbookValidationException>(() => sut.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = 42,
            ProjectId = 10,
            SpaceId = 1,
            Runbook = new UpdateRunbookModel
            {
                Name = "Deploy",
                AllowedEnvironmentIds = [100, 999]
            }
        }));

        ex.Code.ShouldBe("runbook.invalid_allowed_environments");
        aggregateDataProvider.Verify(
            a => a.UpdateMetadataAsync(It.IsAny<Runbook>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RunbookService_UpdateRunbookAsync_UnauthorizedUserWithMissingEnvironment_StillThrowsPermissionDeniedBeforeValidation()
    {
        var runbook = new Runbook { Id = 42, ProjectId = 10, SpaceId = 1, Name = "Deploy", AllowedEnvironmentIds = [100] };

        var runbookDataProvider = new Mock<IRunbookDataProvider>();
        runbookDataProvider.Setup(r => r.GetRunbookByIdAndProjectForUpdateAsync(42, 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(runbook);

        var aggregateDataProvider = new Mock<IRunbookAggregateDataProvider>();
        var projectDataProvider = new Mock<IProjectDataProvider>();
        projectDataProvider.Setup(p => p.GetProjectByIdAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SquidProject { Id = 10, SpaceId = 1, ProjectGroupId = 3, Name = "Project" });

        var currentUser = new Mock<ICurrentUser>();
        currentUser.SetupGet(u => u.IsInternal).Returns(false);
        currentUser.SetupGet(u => u.Id).Returns(7);

        var authorizationService = new Mock<IAuthorizationService>();
        authorizationService.Setup(a => a.GetScopeGrantsAsync(It.IsAny<ResourceScopeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RoleScopeGrant(new HashSet<int> { 10 }, new HashSet<int>(), new HashSet<int> { 100 })]);

        var genericDataProvider = new Mock<IGenericDataProvider>();
        genericDataProvider.Setup(g => g.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task<RunbookDto>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<RunbookDto>> action, CancellationToken ct) => action(ct));

        var historyDataProvider = new Mock<IRunbookHistoryDataProvider>();
        historyDataProvider.Setup(h => h.LockEnvironmentsAsync(It.IsAny<int[]>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([100]);
        historyDataProvider.Setup(h => h.LockRunbookAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var sut = new RunbookService(
            runbookDataProvider.Object,
            aggregateDataProvider.Object,
            projectDataProvider.Object,
            authorizationService.Object,
            currentUser.Object,
            Mock.Of<IRunbookPublicationDataProvider>(),
            Mock.Of<IEnvironmentDataProvider>(),
            Mock.Of<IMachineDataProvider>(),
            Mock.Of<IRunbookRunDataProvider>(),
            Mock.Of<Squid.Core.Services.Deployments.ServerTask.IServerTaskDataProvider>(),
            Mock.Of<ISquidBackgroundJobClient>(),
            genericDataProvider: genericDataProvider.Object,
            historyDataProvider: historyDataProvider.Object);

        await Should.ThrowAsync<Squid.Core.Services.Authorization.Exceptions.PermissionDeniedException>(() => sut.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = 42,
            ProjectId = 10,
            SpaceId = 1,
            Runbook = new UpdateRunbookModel
            {
                Name = "Deploy",
                AllowedEnvironmentIds = [100, 999]
            }
        }));

        aggregateDataProvider.Verify(
            a => a.UpdateMetadataAsync(It.IsAny<Runbook>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RunbookDataProvider_GetRunbookByIdAndProjectForUpdateAsync_DetachesStaleTrackedEntityAndReadsFreshDbState()
    {
        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<SquidDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        await using (var seedDb = new SquidDbContext(options))
        {
            seedDb.Set<Runbook>().Add(new Runbook
            {
                Id = 42,
                ProjectId = 10,
                SpaceId = 1,
                Name = "Initial",
                AllowedEnvironmentIds = [100],
                RunRetentionPolicy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Default),
                PublishedSnapshotId = 1
            });
            await seedDb.SaveChangesAsync();
        }

        await using var scopedDb = new SquidDbContext(options);
        var repository = new EfRepository(scopedDb);
        var provider = new RunbookDataProvider(repository, scopedDb);

        // Simulate a prior operation in the same DI scope (e.g. PlanService.Apply) tracking Runbook #42.
        var staleTracked = await provider.GetRunbookByIdAndProjectAsync(42, 10, CancellationToken.None);
        staleTracked.ShouldNotBeNull();
        staleTracked.AllowedEnvironmentIds.ShouldBe([100]);
        staleTracked.PublishedSnapshotId.ShouldBe(1);

        // Another transaction commits updates to Runbook #42 before our FOR UPDATE lock is acquired.
        await using (var concurrentDb = new SquidDbContext(options))
        {
            var concurrentRow = await concurrentDb.Set<Runbook>().SingleAsync(r => r.Id == 42);
            concurrentRow.AllowedEnvironmentIds = [100, 200];
            concurrentRow.RunRetentionPolicy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Forever);
            concurrentRow.PublishedSnapshotId = 9;
            await concurrentDb.SaveChangesAsync();
        }

        // Loading for update must discard the stale ChangeTracker entry and materialize fresh DB state.
        var fresh = await provider.GetRunbookByIdAndProjectForUpdateAsync(42, 10, CancellationToken.None);

        fresh.ShouldNotBeNull();
        fresh.ShouldNotBeSameAs(staleTracked);
        fresh.AllowedEnvironmentIds.ShouldBe([100, 200]);
        fresh.RunRetentionPolicy.ShouldBe(new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Forever));
        fresh.PublishedSnapshotId.ShouldBe(9);

        // Updating metadata on the refreshed tracked entity must persist cleanly and preserve concurrent changes.
        fresh.Name = "Renamed";
        await scopedDb.SaveChangesAsync();

        await using var verifyDb = new SquidDbContext(options);
        var persisted = await verifyDb.Set<Runbook>().AsNoTracking().SingleAsync(r => r.Id == 42);
        persisted.Name.ShouldBe("Renamed");
        persisted.AllowedEnvironmentIds.ShouldBe([100, 200]);
        persisted.RunRetentionPolicy.ShouldBe(new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Forever));
        persisted.PublishedSnapshotId.ShouldBe(9);
    }
}
