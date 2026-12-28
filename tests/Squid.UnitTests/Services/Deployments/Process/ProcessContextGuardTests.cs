using System.Linq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.UnitTests.Services.Deployments.Process;

public class ProcessContextGuardTests
{
    private readonly Mock<IRepository> _repository = new();
    private readonly Mock<IAuthorizationService> _authorizationService = new();
    private readonly Mock<ICurrentUser> _currentUser = new();
    private readonly ProcessContextGuard _guard;

    public ProcessContextGuardTests()
    {
        _currentUser.Setup(user => user.Id).Returns(42);
        _currentUser.Setup(user => user.IsInternal).Returns(false);
        _authorizationService.Setup(service => service.GetScopeGrantsAsync(
                It.IsAny<ResourceScopeRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([RoleScopeGrant.Unrestricted]);
        _guard = new ProcessContextGuard(
            _repository.Object,
            _authorizationService.Object,
            _currentUser.Object);
    }

    [Fact]
    public async Task ResolveForWriteAsync_RunbookProcess_UsesRunbookEditAndPersistedScope()
    {
        var project = Project(10, 20, 40);
        var runbook = Runbook(30, 10, 20, 40);
        var process = Process(40, 10, 20, DeploymentProcessKind.Runbook, 30);

        SetupQuery(process, project, runbook);

        var context = await _guard.ResolveForWriteAsync(
            new ProcessContextRequest(40, 20, 10, 30));

        context.Kind.ShouldBe(ProcessContextKind.Runbook);
        context.RunbookId.ShouldBe(30);
        context.ProjectId.ShouldBe(10);
        context.SpaceId.ShouldBe(20);

        _authorizationService.Verify(service => service.EnsurePermissionAsync(
            It.Is<PermissionCheckRequest>(request =>
                request.UserId == 42
                && request.Permission == Permission.RunbookEdit
                && request.ProjectId == 10
                && request.SpaceId == 20),
            It.IsAny<CancellationToken>()), Times.Once);
        _authorizationService.Verify(service => service.EnsurePermissionAsync(
            It.Is<PermissionCheckRequest>(request => request.Permission == Permission.ProcessEdit),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResolveForWriteAsync_RunbookProcess_RejectsWhenGrantDoesNotCoverAllowedEnvironments()
    {
        var project = Project(10, 20, 40);
        var runbook = Runbook(30, 10, 20, 40);
        runbook.AllowedEnvironmentIds = [100, 200];
        var process = Process(40, 10, 20, DeploymentProcessKind.Runbook, 30);

        SetupQuery(process, project, runbook);
        _authorizationService.Setup(service => service.GetScopeGrantsAsync(
                It.IsAny<ResourceScopeRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RoleScopeGrant(new HashSet<int>(), new HashSet<int>(), new HashSet<int> { 100 })]);

        await Should.ThrowAsync<PermissionDeniedException>(() =>
            _guard.ResolveForWriteAsync(new ProcessContextRequest(40, 20, 10, 30)));
    }

    [Fact]
    public async Task ResolveForReadAsync_ProjectProcess_UsesProcessView()
    {
        var project = Project(10, 20, 40);
        var process = Process(40, 10, 20, DeploymentProcessKind.ProjectDeployment, null);

        SetupQuery(process, project);

        var context = await _guard.ResolveForReadAsync(
            new ProcessContextRequest(40, 20, 10));

        context.Kind.ShouldBe(ProcessContextKind.ProjectDeployment);
        _authorizationService.Verify(service => service.EnsurePermissionAsync(
            It.Is<PermissionCheckRequest>(request =>
                request.Permission == Permission.ProcessView
                && request.ProjectId == 10
                && request.SpaceId == 20),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ResolveForWriteAsync_RunbookProcessWithoutExplicitRunbookContext_IsRejected()
    {
        var project = Project(10, 20, 40);
        var process = Process(40, 10, 20, DeploymentProcessKind.Runbook, 30);

        SetupQuery(process, project);

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            _guard.ResolveForWriteAsync(new ProcessContextRequest(40, 20, 10)));

        _authorizationService.Verify(service => service.EnsurePermissionAsync(
            It.IsAny<PermissionCheckRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResolveForWriteAsync_WrongRunbookForProcess_IsRejected()
    {
        var project = Project(10, 20, 40);
        var process = Process(40, 10, 20, DeploymentProcessKind.Runbook, 30);
        var anotherRunbook = Runbook(31, 10, 20, 41);

        SetupQuery(process, project, anotherRunbook);

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            _guard.ResolveForWriteAsync(new ProcessContextRequest(40, 20, 10, 31)));

        _authorizationService.Verify(service => service.EnsurePermissionAsync(
            It.IsAny<PermissionCheckRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResolveForWriteAsync_WrongProject_IsRejected()
    {
        var project = Project(10, 20, 40);
        var process = Process(40, 10, 20, DeploymentProcessKind.ProjectDeployment, null);

        SetupQuery(process, project);

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            _guard.ResolveForWriteAsync(new ProcessContextRequest(40, 20, 11)));
    }

    [Fact]
    public async Task ResolveForWriteAsync_ProjectProcessWithDifferentRequestSpace_AuthorizesInPersistedSpace()
    {
        var project = Project(10, 20, 40);
        var process = Process(40, 10, 20, DeploymentProcessKind.ProjectDeployment, null);

        SetupQuery(process, project);

        var context = await _guard.ResolveForWriteAsync(new ProcessContextRequest(40, 21, 10));

        context.Kind.ShouldBe(ProcessContextKind.ProjectDeployment);
        context.SpaceId.ShouldBe(20);
        _authorizationService.Verify(service => service.EnsurePermissionAsync(
            It.Is<PermissionCheckRequest>(request =>
                request.Permission == Permission.ProcessEdit
                && request.ProjectId == 10
                && request.SpaceId == 20),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ResolveForWriteAsync_LegacyProjectProcessWithZeroProjectIdOrMismatchedSpace_FallsBackToOwningProject()
    {
        var project = Project(10, 20, 40);
        var process = Process(40, projectId: 0, spaceId: 0, DeploymentProcessKind.ProjectDeployment, null);

        SetupQuery(process, project);

        var context = await _guard.ResolveForWriteAsync(new ProcessContextRequest(40, SpaceId: 20));

        context.Kind.ShouldBe(ProcessContextKind.ProjectDeployment);
        context.ProjectId.ShouldBe(10);
        context.SpaceId.ShouldBe(20);
        context.ProjectGroupId.ShouldBe(project.ProjectGroupId);
    }

    [Fact]
    public async Task ResolveForWriteAsync_OlderProjectProcess_UsesItsProjectsScope()
    {
        var project = Project(10, 20, 41);
        var process = Process(40, 10, 20, DeploymentProcessKind.ProjectDeployment, null);

        SetupQuery(process, project);

        var context = await _guard.ResolveForWriteAsync(new ProcessContextRequest(40, 20, 10));
        context.Kind.ShouldBe(ProcessContextKind.ProjectDeployment);

        _authorizationService.Verify(service => service.EnsurePermissionAsync(
            It.Is<PermissionCheckRequest>(request => request.Permission == Permission.ProcessEdit
                && request.ProjectId == project.Id && request.ProjectGroupId == project.ProjectGroupId),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ResolveProjectDeploymentAsync_RunbookProcess_IsRejectedAsDeploymentProcess()
    {
        var project = Project(10, 20, 40);
        var runbook = Runbook(30, 10, 20, 40);
        var process = Process(40, 10, 20, DeploymentProcessKind.Runbook, 30);

        SetupQuery(process, project, runbook);

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            _guard.ResolveProjectDeploymentAsync(40, 10, 20));
    }

    [Fact]
    public async Task ResolveForReadAsync_MissingProcess_ThrowsDeploymentEntityNotFoundException()
    {
        SetupQuery(process: null);

        var ex = await Should.ThrowAsync<DeploymentEntityNotFoundException>(() =>
            _guard.ResolveForReadAsync(new ProcessContextRequest(404, 20, 10)));

        ex.ShouldBeAssignableTo<IResourceNotFoundException>();
    }

    [Fact]
    public async Task ResolveForReadAsync_MissingAndCrossSpaceRunbook_ThrowIdenticalMismatchToPreventExistenceOracle()
    {
        var project = Project(10, 20, 40);
        var process = Process(40, 10, 20, DeploymentProcessKind.Runbook, 30);

        SetupQuery(process, project, runbook: null);
        var missingEx = await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            _guard.ResolveForReadAsync(new ProcessContextRequest(40, 20, 10, 999)));

        var foreignRunbook = Runbook(999, projectId: 88, spaceId: 99, processId: 777);
        SetupQuery(process, project, runbook: foreignRunbook);
        var foreignEx = await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            _guard.ResolveForReadAsync(new ProcessContextRequest(40, 20, 10, 999)));

        missingEx.Message.ShouldBe(foreignEx.Message);
    }

    [Fact]
    public async Task ResolveForReadAsync_CrossProjectAndCrossSpaceMismatches_ThrowIdenticalMessageWithoutExistenceOracle()
    {
        var project = Project(10, 20, 40);
        var runbook = Runbook(30, 10, 20, 40);
        var process = Process(40, 10, 20, DeploymentProcessKind.Runbook, 30);

        SetupQuery(process, project, runbook);

        var wrongProjectMatchingRunbook = await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            _guard.ResolveForReadAsync(new ProcessContextRequest(40, 20, ProjectId: 999, RunbookId: 30)));
        var wrongProjectMissingRunbook = await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            _guard.ResolveForReadAsync(new ProcessContextRequest(40, 20, ProjectId: 999, RunbookId: 888)));
        var wrongSpace = await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            _guard.ResolveForReadAsync(new ProcessContextRequest(40, SpaceId: 999, ProjectId: 10, RunbookId: 30)));

        wrongProjectMatchingRunbook.Message.ShouldBe(wrongProjectMissingRunbook.Message);
        wrongSpace.Message.ShouldBe(wrongProjectMatchingRunbook.Message);
        wrongProjectMatchingRunbook.Message.ShouldNotContain("40");
        wrongProjectMatchingRunbook.Message.ShouldNotContain("30");
    }

    [Fact]
    public async Task ResolveForReadAsync_ProjectProcessWithRunbookId_ThrowsMismatchWithoutLeakingProcessId()
    {
        var project = Project(10, 20, 4242);
        var process = Process(4242, 10, 20, DeploymentProcessKind.ProjectDeployment, null);

        SetupQuery(process, project);

        var ex = await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            _guard.ResolveForReadAsync(new ProcessContextRequest(4242, 20, 10, 999)));

        ex.Message.ShouldNotContain("4242");
        ex.Message.ShouldNotContain("999");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task ResolveForWriteAsync_RunbookProcessWithNonPositiveRunbookId_ThrowsMismatch(int runbookId)
    {
        var project = Project(10, 20, 40);
        var process = Process(40, 10, 20, DeploymentProcessKind.Runbook, 30);

        SetupQuery(process, project);

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            _guard.ResolveForWriteAsync(new ProcessContextRequest(40, 20, 10, runbookId)));
    }

    [Fact]
    public async Task EnsurePermissionAsync_InternalUser_UsesNoPermissionLookup()
    {
        _currentUser.Setup(user => user.IsInternal).Returns(true);
        var context = new ProcessContext(
            40,
            10,
            20,
            ProcessContextKind.Runbook,
            30);

        await _guard.EnsurePermissionAsync(context, write: true);

        _authorizationService.Verify(service => service.EnsurePermissionAsync(
            It.IsAny<PermissionCheckRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    private void SetupQuery(
        DeploymentProcess process,
        SquidProject project = null,
        Runbook runbook = null)
    {
        var processes = process == null ? Array.Empty<DeploymentProcess>() : [process];
        var projects = project == null ? Array.Empty<SquidProject>() : [project];
        var runbooks = runbook == null ? Array.Empty<Runbook>() : [runbook];

        _repository.Setup(repository => repository.QueryNoTracking<DeploymentProcess>(
                It.IsAny<System.Linq.Expressions.Expression<Func<DeploymentProcess, bool>>>()))
            .Returns((System.Linq.Expressions.Expression<Func<DeploymentProcess, bool>> predicate) =>
                (predicate == null ? processes.AsQueryable() : processes.AsQueryable().Where(predicate)).BuildMock());

        _repository.Setup(repository => repository.QueryNoTracking<SquidProject>(
                It.IsAny<System.Linq.Expressions.Expression<Func<SquidProject, bool>>>()))
            .Returns((System.Linq.Expressions.Expression<Func<SquidProject, bool>> predicate) =>
                (predicate == null ? projects.AsQueryable() : projects.AsQueryable().Where(predicate)).BuildMock());

        _repository.Setup(repository => repository.QueryNoTracking<Runbook>(
                It.IsAny<System.Linq.Expressions.Expression<Func<Runbook, bool>>>()))
            .Returns((System.Linq.Expressions.Expression<Func<Runbook, bool>> predicate) =>
                (predicate == null ? runbooks.AsQueryable() : runbooks.AsQueryable().Where(predicate)).BuildMock());
    }

    private static SquidProject Project(int id, int spaceId, int deploymentProcessId)
    {
        return new SquidProject
        {
            Id = id,
            SpaceId = spaceId,
            ProjectGroupId = 99,
            DeploymentProcessId = deploymentProcessId,
            Name = $"Project {id}",
            Slug = $"project-{id}"
        };
    }

    private static Runbook Runbook(int id, int projectId, int spaceId, int processId)
    {
        return new Runbook
        {
            Id = id,
            ProjectId = projectId,
            SpaceId = spaceId,
            Name = $"Runbook {id}",
            ProcessId = processId,
            VariableSetId = id + 100
        };
    }

    private static DeploymentProcess Process(
        int id,
        int projectId,
        int spaceId,
        DeploymentProcessKind kind,
        int? ownerId)
    {
        return new DeploymentProcess
        {
            Id = id,
            ProjectId = projectId,
            SpaceId = spaceId,
            ProcessKind = kind,
            OwnerId = ownerId
        };
    }
}
