using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Identity;
using Squid.Message.Models.Authorization;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookRunReadServiceTests
{
    [Fact]
    public async Task GetStatusAsync_MismatchedSpaceId_ThrowsNotFoundBeforeAuthorization()
    {
        var run = new RunbookRun
        {
            Id = 50,
            RunbookId = 10,
            SnapshotId = 20,
            ServerTaskId = 30,
            ProjectId = 40,
            SpaceId = 2,
            EnvironmentId = 60,
            InitiatedBy = 7
        };
        var task = new ServerTaskEntity
        {
            Id = 30,
            ServerTaskType = RunbookTaskTypes.Runbook,
            State = TaskState.Success,
            ProjectId = 40,
            SpaceId = 2,
            EnvironmentId = 60
        };
        var runbook = new Runbook
        {
            Id = 10,
            ProjectId = 40,
            SpaceId = 2,
            Name = "Deploy"
        };
        var project = new SquidProject
        {
            Id = 40,
            SpaceId = 2,
            ProjectGroupId = 5,
            Name = "App"
        };
        var snapshot = new RunbookSnapshot
        {
            Id = 20,
            RunbookId = 10,
            Version = 1
        };
        var environment = new DeploymentEnvironment
        {
            Id = 60,
            SpaceId = 2,
            Name = "Prod"
        };

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<RunbookRun>(It.IsAny<Expression<Func<RunbookRun, bool>>>()))
            .Returns(new[] { run }.AsQueryable().BuildMock());
        repository.Setup(r => r.QueryNoTracking<ServerTaskEntity>(null))
            .Returns(new[] { task }.AsQueryable().BuildMock());
        repository.Setup(r => r.QueryNoTracking<Runbook>(null))
            .Returns(new[] { runbook }.AsQueryable().BuildMock());
        repository.Setup(r => r.QueryNoTracking<SquidProject>(null))
            .Returns(new[] { project }.AsQueryable().BuildMock());
        repository.Setup(r => r.QueryNoTracking<RunbookSnapshot>(null))
            .Returns(new[] { snapshot }.AsQueryable().BuildMock());
        repository.Setup(r => r.QueryNoTracking<DeploymentEnvironment>(null))
            .Returns(new[] { environment }.AsQueryable().BuildMock());

        var auth = new Mock<IAuthorizationService>();
        var currentUser = new Mock<ICurrentUser>();
        currentUser.SetupGet(u => u.IsInternal).Returns(false);
        currentUser.SetupGet(u => u.Id).Returns(99);

        var sut = new RunbookRunReadService(
            repository.Object,
            auth.Object,
            currentUser.Object,
            Mock.Of<IRunbookTaskAccessGuard>(),
            Mock.Of<IServerTaskLogDataProvider>());

        await Should.ThrowAsync<RunbookEntityNotFoundException>(() => sut.GetStatusAsync(50, CancellationToken.None, spaceId: 1));

        auth.Verify(a => a.EnsurePermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        auth.Verify(a => a.CheckPermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetLogsAsync_MismatchedSpaceId_ThrowsNotFoundBeforeAccessGuardAuthorization()
    {
        var run = new RunbookRun
        {
            Id = 51,
            RunbookId = 10,
            SnapshotId = 20,
            ServerTaskId = 31,
            ProjectId = 40,
            SpaceId = 2,
            EnvironmentId = 60
        };

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<RunbookRun>(It.IsAny<Expression<Func<RunbookRun, bool>>>()))
            .Returns(new[] { run }.AsQueryable().BuildMock());

        var auth = new Mock<IAuthorizationService>();
        var accessGuard = new Mock<IRunbookTaskAccessGuard>();
        var currentUser = new Mock<ICurrentUser>();
        currentUser.SetupGet(u => u.IsInternal).Returns(false);
        currentUser.SetupGet(u => u.Id).Returns(99);

        var sut = new RunbookRunReadService(
            repository.Object,
            auth.Object,
            currentUser.Object,
            accessGuard.Object,
            Mock.Of<IServerTaskLogDataProvider>());

        await Should.ThrowAsync<RunbookEntityNotFoundException>(() => sut.GetLogsAsync(51, null, 50, CancellationToken.None, spaceId: 1));

        accessGuard.Verify(g => g.GetReadableRunAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        auth.Verify(a => a.EnsurePermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
