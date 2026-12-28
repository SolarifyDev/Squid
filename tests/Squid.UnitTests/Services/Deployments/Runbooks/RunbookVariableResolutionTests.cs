using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Deployments.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookVariableResolutionTests
{
    private readonly Mock<IProjectDataProvider> _projectDataProvider = new();
    private readonly Mock<IDeploymentDataProvider> _deploymentDataProvider = new();
    private readonly Mock<IDeploymentSnapshotService> _snapshotService = new();
    private readonly Mock<ILibraryVariableSetDataProvider> _libraryVariableSetDataProvider = new();
    private readonly Mock<ICertificateVariableExpander> _certificateExpander = new();
    private readonly DeploymentVariableResolver _resolver;

    public RunbookVariableResolutionTests()
    {
        _resolver = new DeploymentVariableResolver(
            _projectDataProvider.Object,
            _deploymentDataProvider.Object,
            _snapshotService.Object,
            _libraryVariableSetDataProvider.Object,
            _certificateExpander.Object);
    }

    [Fact]
    public async Task ResolveRunbookVariablesAsync_LoadsInMergePrecedenceOrder_LibraryThenProjectThenRunbook()
    {
        var project = new Project
        {
            Id = 10,
            SpaceId = 1,
            VariableSetId = 200,
            IncludedLibraryVariableSetIds = "[11,12]"
        };
        var runbook = new Runbook
        {
            Id = 50,
            ProjectId = 10,
            SpaceId = 1,
            VariableSetId = 300
        };

        List<int> capturedSetIds = null;
        var loadedVariables = new List<VariableDto>
        {
            new() { Name = "Shared", Value = "from-library", VariableSetId = 101 },
            new() { Name = "Shared", Value = "from-project", VariableSetId = 200 },
            new() { Name = "Shared", Value = "from-runbook", VariableSetId = 300 }
        };

        _libraryVariableSetDataProvider
            .Setup(l => l.GetByIdsAsync(It.Is<List<int>>(ids => ids.SequenceEqual(new[] { 11, 12 })), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LibraryVariableSet>
            {
                new() { Id = 11, VariableSetId = 101 },
                new() { Id = 12, VariableSetId = 102 }
            });

        _snapshotService
            .Setup(s => s.LoadVariablesFromSetIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .Callback<List<int>, CancellationToken>((ids, _) => capturedSetIds = ids.ToList())
            .ReturnsAsync(loadedVariables);

        var result = await _resolver.ResolveRunbookVariablesAsync(project, runbook, CancellationToken.None);

        capturedSetIds.ShouldBe([101, 102, 200, 300]);
        result.ShouldBeSameAs(loadedVariables);
        _snapshotService.Verify(s => s.SnapshotVariableSetFromIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()), Times.Never);
        _snapshotService.Verify(s => s.LoadVariableSetSnapshotAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResolveRunbookVariablesAsync_ExpandsCertificateVariables()
    {
        var project = new Project
        {
            Id = 10,
            SpaceId = 1,
            VariableSetId = 200,
            IncludedLibraryVariableSetIds = "[]"
        };
        var runbook = new Runbook
        {
            Id = 50,
            ProjectId = 10,
            SpaceId = 1,
            VariableSetId = 300
        };

        var certVariable = new VariableDto
        {
            Name = "TlsCert",
            Value = "42",
            Type = VariableType.Certificate,
            VariableSetId = 300
        };
        var loadedVariables = new List<VariableDto> { certVariable };

        _snapshotService
            .Setup(s => s.LoadVariablesFromSetIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(loadedVariables);

        _certificateExpander
            .Setup(e => e.ExpandAsync(loadedVariables, It.IsAny<CancellationToken>()))
            .Callback<List<VariableDto>, CancellationToken>((vars, _) =>
                vars.Add(new VariableDto { Name = "TlsCert.Thumbprint", Value = "ABCDEF123456" }))
            .Returns(Task.CompletedTask);

        var result = await _resolver.ResolveRunbookVariablesAsync(project, runbook, CancellationToken.None);

        _certificateExpander.Verify(e => e.ExpandAsync(loadedVariables, It.IsAny<CancellationToken>()), Times.Once);
        result.ShouldContain(v => v.Name == "TlsCert.Thumbprint" && v.Value == "ABCDEF123456");
    }

    [Fact]
    public async Task ResolveRunbookVariablesAsync_IsolatesFromOtherRunbooksAndOtherProjects()
    {
        var targetProject = new Project
        {
            Id = 10,
            SpaceId = 1,
            VariableSetId = 200,
            IncludedLibraryVariableSetIds = "[11]"
        };
        var otherProject = new Project
        {
            Id = 20,
            SpaceId = 1,
            VariableSetId = 900,
            IncludedLibraryVariableSetIds = "[99]"
        };
        var targetRunbook = new Runbook
        {
            Id = 50,
            ProjectId = targetProject.Id,
            SpaceId = 1,
            VariableSetId = 300
        };
        var siblingRunbook = new Runbook
        {
            Id = 51,
            ProjectId = targetProject.Id,
            SpaceId = 1,
            VariableSetId = 301
        };

        List<int> requestedLibraryIds = null;
        List<int> requestedVariableSetIds = null;

        _libraryVariableSetDataProvider
            .Setup(l => l.GetByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .Callback<List<int>, CancellationToken>((ids, _) => requestedLibraryIds = ids.ToList())
            .ReturnsAsync(new List<LibraryVariableSet>
            {
                new() { Id = 11, VariableSetId = 101 }
            });

        _snapshotService
            .Setup(s => s.LoadVariablesFromSetIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .Callback<List<int>, CancellationToken>((ids, _) => requestedVariableSetIds = ids.ToList())
            .ReturnsAsync(new List<VariableDto>());

        await _resolver.ResolveRunbookVariablesAsync(targetProject, targetRunbook, CancellationToken.None);

        requestedLibraryIds.ShouldBe([11]);
        requestedVariableSetIds.ShouldBe([101, targetProject.VariableSetId, targetRunbook.VariableSetId]);
        requestedVariableSetIds.ShouldNotContain(otherProject.VariableSetId);
        requestedVariableSetIds.ShouldNotContain(siblingRunbook.VariableSetId);
        _projectDataProvider.Verify(p => p.GetProjectByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResolveRunbookVariablesAsync_OmitsNonPositiveSetIdsAndSkipsLibraryQueryWhenEmpty()
    {
        var project = new Project
        {
            Id = 10,
            SpaceId = 1,
            VariableSetId = 0,
            IncludedLibraryVariableSetIds = ""
        };
        var runbook = new Runbook
        {
            Id = 50,
            ProjectId = 10,
            SpaceId = 1,
            VariableSetId = 300
        };

        List<int> capturedSetIds = null;
        _snapshotService
            .Setup(s => s.LoadVariablesFromSetIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .Callback<List<int>, CancellationToken>((ids, _) => capturedSetIds = ids.ToList())
            .ReturnsAsync(new List<VariableDto>());

        await _resolver.ResolveRunbookVariablesAsync(project, runbook, CancellationToken.None);

        capturedSetIds.ShouldBe([300]);
        _libraryVariableSetDataProvider.Verify(
            l => l.GetByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
