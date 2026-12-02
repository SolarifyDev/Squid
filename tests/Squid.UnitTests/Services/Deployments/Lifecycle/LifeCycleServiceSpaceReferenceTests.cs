using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.LifeCycle.Exceptions;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.LifeCycle;

namespace Squid.UnitTests.Services.Deployments.Lifecycle;

/// <summary>Every write of a lifecycle's phase environments goes through the same-space check, against the space the lifecycle is stored in, before anything is written.</summary>
public class LifeCycleServiceSpaceReferenceTests
{
    private const int StoredSpace = 3;

    private readonly Mock<ILifeCycleDataProvider> _dataProvider = new();
    private readonly Mock<ISpaceReferenceValidator> _spaceReferences = new();
    private readonly LifeCycleService _sut;

    public LifeCycleServiceSpaceReferenceTests()
    {
        var mapper = new MapperConfiguration(cfg => cfg.AddProfile<LifecycleMapping>()).CreateMapper();

        _sut = new LifeCycleService(mapper, _dataProvider.Object, _spaceReferences.Object);

        _dataProvider.Setup(p => p.GetLifecycleByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(() => new Squid.Core.Persistence.Entities.Deployments.Lifecycle { Id = 1, SpaceId = StoredSpace, Name = "stored" });
        _dataProvider.Setup(p => p.GetPhasesByLifecycleIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(() => [new LifecyclePhase { Id = 11, LifecycleId = 1 }, new LifecyclePhase { Id = 12, LifecycleId = 1 }]);
        _dataProvider.Setup(p => p.GetPhaseEnvironmentsByPhaseIdsAsync(It.Is<List<int>>(ids => ids.SequenceEqual(new[] { 11, 12 })), It.IsAny<CancellationToken>())).ReturnsAsync([new LifecyclePhaseEnvironment { PhaseId = 11, EnvironmentId = 8 }, new LifecyclePhaseEnvironment { PhaseId = 12, EnvironmentId = 9 }]);
    }

    private static List<LifecyclePhaseModel> Phases() =>
    [
        new() { Name = "a", SortOrder = 1, AutomaticDeploymentTargetIds = [5], OptionalDeploymentTargetIds = [6] },
        new() { Name = "b", SortOrder = 2, AutomaticDeploymentTargetIds = [7], OptionalDeploymentTargetIds = [] }
    ];

    private static CreateOrUpdateLifeCycleModel Model(int spaceId) => new() { Lifecycle = new LifeCycleModel { Name = "l", Slug = "l", SpaceId = spaceId }, Phases = Phases() };

    private void VerifyChecked(int spaceId, int[] ids, int[] stored) => _spaceReferences.Verify(v => v.EnsureInSpaceAsync(spaceId, ResourceKind.Environment, It.Is<IEnumerable<int>>(actual => actual.OrderBy(i => i).SequenceEqual(ids)), It.Is<IEnumerable<int>>(actual => actual.OrderBy(i => i).SequenceEqual(stored)), It.IsAny<CancellationToken>()), Times.Once);

    private void GivenRefused() => _spaceReferences.Setup(v => v.EnsureInSpaceAsync(It.IsAny<int>(), It.IsAny<ResourceKind>(), It.IsAny<IEnumerable<int>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ReferencesOutsideSpaceException(1, ResourceKind.Environment, [20]));

    private void VerifyNothingWritten()
    {
        _dataProvider.Verify(p => p.AddLifecycleAsync(It.IsAny<Squid.Core.Persistence.Entities.Deployments.Lifecycle>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _dataProvider.Verify(p => p.UpdateLifecycleAsync(It.IsAny<Squid.Core.Persistence.Entities.Deployments.Lifecycle>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _dataProvider.Verify(p => p.DeletePhaseAsync(It.IsAny<LifecyclePhase>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _dataProvider.Verify(p => p.OpenPhaseOrderGapAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _dataProvider.Verify(p => p.AddPhasesAsync(It.IsAny<List<LifecyclePhase>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_ChecksTheAutomaticAndOptionalEnvironmentsOfEveryPhase_InTheModelSpace()
    {
        await _sut.CreateLifeCycleAsync(new CreateLifeCycleCommand { LifecyclePhase = Model(4) }, CancellationToken.None);

        VerifyChecked(4, [5, 6, 7], []);
    }

    [Fact]
    public async Task Update_ChecksInTheStoredSpace_KeepingTheEnvironmentsThePhasesAlreadyTarget()
    {
        await _sut.UpdateLifeCycleAsync(new UpdateLifeCycleCommand { Id = 1, LifecyclePhase = Model(99) }, CancellationToken.None);

        VerifyChecked(StoredSpace, [5, 6, 7], [8, 9]);
    }

    [Fact]
    public async Task InsertPhase_ChecksInTheLifecycleSpace_KeepingTheEnvironmentsThePhasesAlreadyTarget()
    {
        await _sut.InsertPhaseAsync(1, Phases()[0], 1, CancellationToken.None);

        VerifyChecked(StoredSpace, [5, 6], [8, 9]);
    }

    [Fact]
    public async Task InsertPhase_IntoAMissingLifecycle_IsNotFound()
    {
        await Should.ThrowAsync<LifecycleNotFoundException>(() => _sut.InsertPhaseAsync(404, Phases()[0], 1, CancellationToken.None));
    }

    [Fact]
    public async Task NullTargetLists_AreNoReference()
    {
        var model = new CreateOrUpdateLifeCycleModel { Lifecycle = new LifeCycleModel { Name = "l", SpaceId = 4 }, Phases = [new LifecyclePhaseModel { Name = "a", AutomaticDeploymentTargetIds = null, OptionalDeploymentTargetIds = null }] };

        _dataProvider.Setup(p => p.AddPhasesAsync(It.IsAny<List<LifecyclePhase>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("stop after the check"));

        await Should.ThrowAsync<InvalidOperationException>(() => _sut.CreateLifeCycleAsync(new CreateLifeCycleCommand { LifecyclePhase = model }, CancellationToken.None));

        VerifyChecked(4, [], []);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("insert-phase")]
    public async Task RefusedEnvironments_WriteNothing(string write)
    {
        GivenRefused();

        Func<Task> act = write switch
        {
            "create" => () => _sut.CreateLifeCycleAsync(new CreateLifeCycleCommand { LifecyclePhase = Model(4) }, CancellationToken.None),
            "update" => () => _sut.UpdateLifeCycleAsync(new UpdateLifeCycleCommand { Id = 1, LifecyclePhase = Model(4) }, CancellationToken.None),
            _ => () => _sut.InsertPhaseAsync(1, Phases()[0], 1, CancellationToken.None)
        };

        await Should.ThrowAsync<ReferencesOutsideSpaceException>(act);

        VerifyNothingWritten();
    }
}
