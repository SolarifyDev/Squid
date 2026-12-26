using System.Linq;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.DeploymentCompletions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.ProjectGroup;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.UnitTests.Services.Deployments.Projects;

/// <summary>Every write of a project's project group, lifecycle, library variable sets and cloned-from project goes through the same-space check, against the space the project is stored in, before anything is written.</summary>
public class ProjectServiceSpaceReferenceTests
{
    private const int StoredSpace = 3;

    private readonly Mock<IProjectDataProvider> _projects = new();
    private readonly Mock<ISpaceReferenceValidator> _spaceReferences = new();
    private readonly ProjectService _sut;

    public ProjectServiceSpaceReferenceTests()
    {
        var mapper = new MapperConfiguration(cfg => cfg.AddProfile<ProjectMapping>()).CreateMapper();

        _sut = new ProjectService(mapper, Mock.Of<IRepository>(), _projects.Object, Mock.Of<IVariableDataProvider>(), Mock.Of<IDeploymentProcessDataProvider>(), Mock.Of<IChannelDataProvider>(c => c.GetDefaultChannelIdsByProjectIdsAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()) == Task.FromResult(new Dictionary<int, int>())), Mock.Of<IProjectGroupDataProvider>(), Mock.Of<IEnvironmentDataProvider>(), Mock.Of<ILifeCycleDataProvider>(), Mock.Of<ILifecycleProgressionEvaluator>(), Mock.Of<ILifecycleResolver>(), Mock.Of<IDeploymentCompletionDataProvider>(), Mock.Of<IResourceScopeFilter>(), _spaceReferences.Object, Mock.Of<IRoleGivingGuard>(), new RunsAtOnce(), Mock.Of<IReleaseDeployabilityReader>());

        _projects.Setup(p => p.GetProjectByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(() => new ProjectEntity { Id = 1, SpaceId = StoredSpace, Name = "stored", ProjectGroupId = 20, LifecycleId = 30, IncludedLibraryVariableSetIds = "[40,41]", ClonedFromProjectId = 50 });
    }

    private static CreateOrUpdateProjectModel Model(int spaceId, int groupId = 21, int lifecycleId = 31, int? clonedFrom = 51) => new() { Name = "p", ProjectGroupId = groupId, LifecycleId = lifecycleId, IncludedLibraryVariableSetIds = [40, 42], ClonedFromProjectId = clonedFrom, SpaceId = spaceId };

    private void VerifyChecked(int spaceId, ResourceKind kind, int[] ids, int[] stored) => _spaceReferences.Verify(v => v.EnsureInSpaceAsync(spaceId, kind, It.Is<IEnumerable<int>>(actual => actual.OrderBy(i => i).SequenceEqual(ids)), It.Is<IEnumerable<int>>(actual => (actual ?? Array.Empty<int>()).OrderBy(i => i).SequenceEqual(stored)), It.IsAny<CancellationToken>()), Times.Once);

    private void GivenRefused() => _spaceReferences.Setup(v => v.EnsureInSpaceAsync(It.IsAny<int>(), It.IsAny<ResourceKind>(), It.IsAny<IEnumerable<int>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ReferencesOutsideSpaceException(StoredSpace, ResourceKind.Lifecycle, [99]));

    [Fact]
    public async Task Create_ChecksEveryReference_InTheModelSpace_WithNothingStored()
    {
        await _sut.CreateProjectAsync(new CreateProjectCommand { Project = Model(4) }, CancellationToken.None);

        VerifyChecked(4, ResourceKind.ProjectGroup, [21], []);
        VerifyChecked(4, ResourceKind.Lifecycle, [31], []);
        VerifyChecked(4, ResourceKind.LibraryVariableSet, [40, 42], []);
        VerifyChecked(4, ResourceKind.Project, [51], []);
    }

    [Fact]
    public async Task Update_ChecksInTheStoredSpace_KeepingWhatTheProjectAlreadyReferences()
    {
        await _sut.UpdateProjectAsync(new UpdateProjectCommand { Id = 1, Project = Model(99) }, CancellationToken.None);

        VerifyChecked(StoredSpace, ResourceKind.ProjectGroup, [21], [20]);
        VerifyChecked(StoredSpace, ResourceKind.Lifecycle, [31], [30]);
        VerifyChecked(StoredSpace, ResourceKind.LibraryVariableSet, [40, 42], [40, 41]);
        VerifyChecked(StoredSpace, ResourceKind.Project, [51], [50]);
    }

    [Fact]
    public async Task ZeroAndNullIds_AreNoReference()
    {
        await _sut.UpdateProjectAsync(new UpdateProjectCommand { Id = 1, Project = Model(StoredSpace, groupId: 0, lifecycleId: 0, clonedFrom: null) }, CancellationToken.None);

        VerifyChecked(StoredSpace, ResourceKind.ProjectGroup, [], [20]);
        VerifyChecked(StoredSpace, ResourceKind.Lifecycle, [], [30]);
        VerifyChecked(StoredSpace, ResourceKind.Project, [], [50]);
    }

    [Fact]
    public async Task Update_WithoutAModel_ChecksNothing()
    {
        await _sut.UpdateProjectAsync(new UpdateProjectCommand { Id = 1, Project = null }, CancellationToken.None);

        _spaceReferences.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusedReferences_WriteNothing(bool create)
    {
        GivenRefused();

        Func<Task> act = create ? () => _sut.CreateProjectAsync(new CreateProjectCommand { Project = Model(4) }, CancellationToken.None) : () => _sut.UpdateProjectAsync(new UpdateProjectCommand { Id = 1, Project = Model(4) }, CancellationToken.None);

        await Should.ThrowAsync<ReferencesOutsideSpaceException>(act);

        _projects.Verify(p => p.AddProjectAsync(It.IsAny<ProjectEntity>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _projects.Verify(p => p.UpdateProjectAsync(It.IsAny<ProjectEntity>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class RunsAtOnce : IRoleGivingTransaction
    {
        public Task AcquireLockAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<T> RunAsync<T>(Func<Task<T>> change, CancellationToken ct) => change();
    }
}
