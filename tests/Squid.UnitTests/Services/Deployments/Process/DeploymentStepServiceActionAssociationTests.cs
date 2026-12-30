using System.Collections.Generic;
using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Process.Action;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;

namespace Squid.UnitTests.Services.Deployments.Process;

public class DeploymentStepServiceActionAssociationTests
{
    // ========== Create: Environments Persisted ==========

    [Fact]
    public async Task CreateStep_WithActionEnvironments_PersistsToTable()
    {
        var (service, mocks) = CreateServiceWithMocks();

        var command = BuildCreateCommand(environments: new List<int> { 5, 10 });

        await service.CreateDeploymentStepAsync(command, CancellationToken.None);

        mocks.ActionEnvironment.Verify(p => p.AddActionEnvironmentsAsync(It.Is<List<ActionEnvironment>>(list => list.Count == 2 && list.Any(e => e.EnvironmentId == 5) && list.Any(e => e.EnvironmentId == 10)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateStep_WithNoEnvironments_DoesNotPersist()
    {
        var (service, mocks) = CreateServiceWithMocks();

        var command = BuildCreateCommand(environments: new List<int>());

        await service.CreateDeploymentStepAsync(command, CancellationToken.None);

        mocks.ActionEnvironment.Verify(p => p.AddActionEnvironmentsAsync(It.IsAny<List<ActionEnvironment>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ========== Create: ExcludedEnvironments Persisted ==========

    [Fact]
    public async Task CreateStep_WithExcludedEnvironments_PersistsToTable()
    {
        var (service, mocks) = CreateServiceWithMocks();

        var command = BuildCreateCommand(excludedEnvironments: new List<int> { 99 });

        await service.CreateDeploymentStepAsync(command, CancellationToken.None);

        mocks.ActionExcludedEnvironment.Verify(p => p.AddActionExcludedEnvironmentsAsync(It.Is<List<ActionExcludedEnvironment>>(list => list.Count == 1 && list[0].EnvironmentId == 99), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ========== Create: Channels Persisted ==========

    [Fact]
    public async Task CreateStep_WithActionChannels_PersistsToTable()
    {
        var (service, mocks) = CreateServiceWithMocks();

        var command = BuildCreateCommand(channels: new List<int> { 20, 30 });

        await service.CreateDeploymentStepAsync(command, CancellationToken.None);

        mocks.ActionChannel.Verify(p => p.AddActionChannelsAsync(It.Is<List<ActionChannel>>(list => list.Count == 2 && list.Any(c => c.ChannelId == 20)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateStep_WithNoChannels_DoesNotPersist()
    {
        var (service, mocks) = CreateServiceWithMocks();

        var command = BuildCreateCommand(channels: new List<int>());

        await service.CreateDeploymentStepAsync(command, CancellationToken.None);

        mocks.ActionChannel.Verify(p => p.AddActionChannelsAsync(It.IsAny<List<ActionChannel>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ========== Read: Associations Loaded Into DTO ==========

    [Fact]
    public async Task GetStep_LoadsEnvironmentsIntoActionDto()
    {
        var (service, mocks) = CreateServiceWithMocks();

        mocks.ActionEnvironment.Setup(p => p.GetActionEnvironmentsByActionIdsAsync(It.Is<List<int>>(ids => ids.SequenceEqual(new[] { 1 })), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ActionEnvironment> { new() { ActionId = 1, EnvironmentId = 5 }, new() { ActionId = 1, EnvironmentId = 10 } });

        var result = await service.GetDeploymentStepByIdAsync(1, CancellationToken.None);

        result.Data.Actions[0].Environments.ShouldBe(new List<int> { 5, 10 });
    }

    [Fact]
    public async Task GetStep_LoadsExcludedEnvironmentsIntoActionDto()
    {
        var (service, mocks) = CreateServiceWithMocks();

        mocks.ActionExcludedEnvironment.Setup(p => p.GetActionExcludedEnvironmentsByActionIdsAsync(It.Is<List<int>>(ids => ids.SequenceEqual(new[] { 1 })), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ActionExcludedEnvironment> { new() { ActionId = 1, EnvironmentId = 99 } });

        var result = await service.GetDeploymentStepByIdAsync(1, CancellationToken.None);

        result.Data.Actions[0].ExcludedEnvironments.ShouldBe(new List<int> { 99 });
    }

    [Fact]
    public async Task GetStep_LoadsChannelsIntoActionDto()
    {
        var (service, mocks) = CreateServiceWithMocks();

        mocks.ActionChannel.Setup(p => p.GetActionChannelsByActionIdsAsync(It.Is<List<int>>(ids => ids.SequenceEqual(new[] { 1 })), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ActionChannel> { new() { ActionId = 1, ChannelId = 20 } });

        var result = await service.GetDeploymentStepByIdAsync(1, CancellationToken.None);

        result.Data.Actions[0].Channels.ShouldBe(new List<int> { 20 });
    }

    // ========== Combined: All Associations ==========

    [Fact]
    public async Task CreateStep_WithAllAssociations_PersistsAll()
    {
        var (service, mocks) = CreateServiceWithMocks();

        var command = BuildCreateCommand(environments: new List<int> { 1 }, excludedEnvironments: new List<int> { 2 }, channels: new List<int> { 3 });

        await service.CreateDeploymentStepAsync(command, CancellationToken.None);

        mocks.ActionEnvironment.Verify(p => p.AddActionEnvironmentsAsync(It.Is<List<ActionEnvironment>>(list => list.Count == 1), It.IsAny<CancellationToken>()), Times.Once);
        mocks.ActionExcludedEnvironment.Verify(p => p.AddActionExcludedEnvironmentsAsync(It.Is<List<ActionExcludedEnvironment>>(list => list.Count == 1), It.IsAny<CancellationToken>()), Times.Once);
        mocks.ActionChannel.Verify(p => p.AddActionChannelsAsync(It.Is<List<ActionChannel>>(list => list.Count == 1), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ========== Insert action: package Run Script order ==========

    [Theory]
    [InlineData(SpecialVariables.ScriptSources.Package)]
    [InlineData("#{ScriptSource}")]
    public async Task InsertAction_PackageRunScriptIntoABeforeAcquisitionStep_IsRejected(string source)
    {
        var (service, mocks) = CreateServiceWithMocks();
        mocks.Step.Setup(p => p.GetDeploymentStepByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStep { Id = 1, Name = "Step 1", PackageRequirement = SpecialVariables.PackageRequirements.BeforePackageAcquisition });

        var action = new CreateOrUpdateDeploymentActionModel
        {
            Name = "Run Script",
            ActionType = SpecialVariables.ActionTypes.Script,
            Properties =
            [
                new() { PropertyName = SpecialVariables.Action.ScriptSource, PropertyValue = source },
                new() { PropertyName = SpecialVariables.Action.ScriptFileName, PropertyValue = "deploy.sh" },
                new() { PropertyName = SpecialVariables.Action.PackageId, PropertyValue = "scripts" },
                new() { PropertyName = SpecialVariables.Action.PackageFeedId, PropertyValue = "5" }
            ]
        };

        await Should.ThrowAsync<DeploymentValidationException>(() => service.InsertActionAsync(1, action, 1, CancellationToken.None));

        mocks.Action.Verify(a => a.AddDeploymentActionAsync(It.IsAny<DeploymentAction>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task InsertStep_WhenContextIsRejected_DoesNotMoveStepOrderOrInsertStep()
    {
        var (service, mocks, processContextGuard) = CreateServiceWithGuard();
        var command = BuildCreateCommand();
        command.ProjectId = 7;
        processContextGuard
            .Setup(guard => guard.ResolveProjectDeploymentAsync(command.ProcessId, 7, null, null, CancellationToken.None))
            .ThrowsAsync(new ProcessContextMismatchException("Process context does not match."));

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            service.InsertDeploymentStepAsync(command, 1, CancellationToken.None));

        mocks.Step.Verify(p => p.OpenStepOrderGapAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        mocks.Step.Verify(p => p.AddDeploymentStepAsync(It.IsAny<DeploymentStep>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task InsertAction_WhenContextIsRejected_DoesNotMoveActionOrderOrInsertAction()
    {
        var (service, mocks, processContextGuard) = CreateServiceWithGuard();
        mocks.Step.Setup(p => p.GetDeploymentStepByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStep { Id = 1, ProcessId = 2 });
        processContextGuard
            .Setup(guard => guard.ResolveProjectDeploymentAsync(2, null, null, null, CancellationToken.None))
            .ThrowsAsync(new ProcessContextMismatchException("Process context does not match."));

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            service.InsertActionAsync(1, new CreateOrUpdateDeploymentActionModel { Name = "Action" }, 1, CancellationToken.None));

        mocks.Action.Verify(p => p.OpenActionOrderGapAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        mocks.Action.Verify(p => p.AddDeploymentActionAsync(It.IsAny<DeploymentAction>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(10)]
    public async Task UpdateStep_WithDuplicateActionId_ThrowsProcessContextMismatchException(int? runbookId)
    {
        var (service, mocks, _) = CreateServiceWithGuard();
        var command = new UpdateDeploymentStepCommand
        {
            Id = 1,
            SpaceId = 1,
            RunbookId = runbookId,
            Step = new CreateOrUpdateDeploymentStepModel
            {
                Name = "Updated Step",
                StepType = "Action",
                Condition = "Success",
                Actions =
                [
                    new() { Id = 7, Name = "Action A", ActionType = "Squid.Script" },
                    new() { Id = 7, Name = "Action B", ActionType = "Squid.Script" }
                ]
            }
        };

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            service.UpdateDeploymentStepAsync(command, CancellationToken.None));

        mocks.Step.Verify(p => p.UpdateDeploymentStepAsync(It.IsAny<DeploymentStep>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(0, null)]
    [InlineData(null, null)]
    public async Task GetStep_NormalizesAndForwardsExplicitSpaceIdEvenWithoutOtherContext(int? requestedSpaceId, int? expectedSpaceId)
    {
        var (service, _, guard) = CreateServiceWithGuard();

        await service.GetDeploymentStepAsync(
            new Squid.Message.Requests.Deployments.Process.Step.GetDeploymentStepRequest
            {
                Id = 1,
                SpaceId = requestedSpaceId
            },
            CancellationToken.None);

        guard.Verify(g => g.ResolveForReadAsync(
            It.Is<ProcessContextRequest>(r => r.ProcessId == 1 && r.SpaceId == expectedSpaceId && r.ProjectId == null && r.RunbookId == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ListDeploymentSteps_NonRunbook_ValidatesReadContextWithNormalizedSpaceId()
    {
        var (service, mocks, guard) = CreateServiceWithGuard();
        mocks.Step.Setup(p => p.GetDeploymentStepPageAsync(1, 0, 20, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Squid.Message.Response.PagedResult<DeploymentStep> { Items = [], TotalCount = 0 });

        await service.ListDeploymentStepsAsync(
            new Squid.Message.Requests.Deployments.Process.Step.ListDeploymentStepsRequest
            {
                ProcessId = 1,
                SpaceId = 3,
                Skip = 0,
                Take = 20
            },
            CancellationToken.None);

        guard.Verify(g => g.ResolveForReadAsync(
            It.Is<ProcessContextRequest>(r => r.ProcessId == 1 && r.SpaceId == 3 && r.RunbookId == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteDeploymentSteps_NonRunbook_ForwardsExplicitSpaceIdEvenWithoutProjectId()
    {
        var (service, mocks, guard) = CreateServiceWithGuard();
        mocks.Step.Setup(p => p.GetDeploymentStepsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DeploymentStep { Id = 1, ProcessId = 1 }]);

        await service.DeleteDeploymentStepsAsync(
            new DeleteDeploymentStepCommand
            {
                Ids = [1],
                SpaceId = 4
            },
            CancellationToken.None);

        guard.Verify(g => g.ResolveForWriteAsync(
            It.Is<ProcessContextRequest>(r => r.ProcessId == 1 && r.SpaceId == 4 && r.ProjectId == null && r.RunbookId == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ========== Test Infrastructure ==========

    private record MockProviders(
        Mock<IDeploymentStepDataProvider> Step,
        Mock<IDeploymentStepPropertyDataProvider> StepProperty,
        Mock<IDeploymentActionDataProvider> Action,
        Mock<IDeploymentActionPropertyDataProvider> ActionProperty,
        Mock<IActionEnvironmentDataProvider> ActionEnvironment,
        Mock<IActionExcludedEnvironmentDataProvider> ActionExcludedEnvironment,
        Mock<IActionChannelDataProvider> ActionChannel,
        Mock<IActionMachineRoleDataProvider> ActionMachineRole);

    private static (DeploymentStepService Service, MockProviders Mocks) CreateServiceWithMocks()
    {
        var (service, mocks, _) = CreateServiceWithGuard();
        return (service, mocks);
    }

    private static (DeploymentStepService Service, MockProviders Mocks, Mock<IProcessContextGuard> Guard) CreateServiceWithGuard()
    {
        var mapper = new MapperConfiguration(cfg => cfg.AddProfile<DeploymentProcessMapping>()).CreateMapper();

        var stepProvider = new Mock<IDeploymentStepDataProvider>();
        var stepPropertyProvider = new Mock<IDeploymentStepPropertyDataProvider>();
        var actionProvider = new Mock<IDeploymentActionDataProvider>();
        var actionPropertyProvider = new Mock<IDeploymentActionPropertyDataProvider>();
        var actionEnvProvider = new Mock<IActionEnvironmentDataProvider>();
        var actionExEnvProvider = new Mock<IActionExcludedEnvironmentDataProvider>();
        var actionChannelProvider = new Mock<IActionChannelDataProvider>();
        var actionMachineRoleProvider = new Mock<IActionMachineRoleDataProvider>();
        var processContextGuard = new Mock<IProcessContextGuard>();

        processContextGuard
            .Setup(guard => guard.ResolveForWriteAsync(It.IsAny<ProcessContextRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessContext(
                1,
                1,
                1,
                ProcessContextKind.ProjectDeployment,
                null));
        processContextGuard
            .Setup(guard => guard.ResolveForReadAsync(It.IsAny<ProcessContextRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessContext(
                1,
                1,
                1,
                ProcessContextKind.ProjectDeployment,
                null));
        actionProvider
            .Setup(provider => provider.AllBelongToStepAsync(
                It.IsAny<List<int>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Default: step insert assigns Id = 1
        stepProvider.Setup(p => p.AddDeploymentStepAsync(It.IsAny<DeploymentStep>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<DeploymentStep, bool, CancellationToken>((s, _, _) => s.Id = 1)
            .Returns(Task.CompletedTask);
        stepProvider.Setup(p => p.GetDeploymentStepsByProcessIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentStep>());

        // Default: action insert assigns Id = 1
        actionProvider.Setup(p => p.AddDeploymentActionAsync(It.IsAny<DeploymentAction>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<DeploymentAction, bool, CancellationToken>((a, _, _) => a.Id = 1)
            .Returns(Task.CompletedTask);

        // Default: GetStepById returns step with one action (for read tests)
        stepProvider.Setup(p => p.GetDeploymentStepByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStep { Id = 1, ProcessId = 1, Name = "Step 1", StepType = "Action", Condition = "Success" });
        actionProvider.Setup(p => p.GetDeploymentActionsByStepIdsAsync(It.Is<List<int>>(ids => ids.SequenceEqual(new[] { 1 })), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentAction> { new() { Id = 1, StepId = 1, Name = "Action 1", ActionType = "Squid.Script" } });
        actionPropertyProvider.Setup(p => p.GetDeploymentActionPropertiesByActionIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentActionProperty>());
        stepPropertyProvider.Setup(p => p.GetDeploymentStepPropertiesByStepIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentStepProperty>());

        // Default: empty association lists for read
        actionEnvProvider.Setup(p => p.GetActionEnvironmentsByActionIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ActionEnvironment>());
        actionExEnvProvider.Setup(p => p.GetActionExcludedEnvironmentsByActionIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ActionExcludedEnvironment>());
        actionChannelProvider.Setup(p => p.GetActionChannelsByActionIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ActionChannel>());

        var transactions = new Mock<Squid.Core.Services.Common.IGenericDataProvider>();
        transactions
            .Setup(t => t.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task<Squid.Message.Events.Deployments.Step.DeploymentStepCreatedEvent>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<Squid.Message.Events.Deployments.Step.DeploymentStepCreatedEvent>> action, CancellationToken ct) => action(ct));
        transactions
            .Setup(t => t.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task<Squid.Message.Events.Deployments.Step.DeploymentStepUpdatedEvent>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<Squid.Message.Events.Deployments.Step.DeploymentStepUpdatedEvent>> action, CancellationToken ct) => action(ct));
        transactions
            .Setup(t => t.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task<Squid.Message.Events.Deployments.Step.DeploymentStepDeletedEvent>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<Squid.Message.Events.Deployments.Step.DeploymentStepDeletedEvent>> action, CancellationToken ct) => action(ct));
        transactions
            .Setup(t => t.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task<Squid.Message.Events.Deployments.Step.DeploymentStepsReorderedEvent>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<Squid.Message.Events.Deployments.Step.DeploymentStepsReorderedEvent>> action, CancellationToken ct) => action(ct));

        var service = new DeploymentStepService(
            mapper,
            stepProvider.Object,
            stepPropertyProvider.Object,
            actionProvider.Object,
            actionPropertyProvider.Object,
            actionEnvProvider.Object,
            actionExEnvProvider.Object,
            actionChannelProvider.Object,
            actionMachineRoleProvider.Object,
            Mock.Of<IDeploymentStepSpaceReferences>(),
            Mock.Of<IDeploymentActionSpecCheck>(),
            new Lazy<IAtRestSecretProtector>(Mock.Of<IAtRestSecretProtector>),
            processContextGuard.Object,
            transactions.Object);
        var mocks = new MockProviders(stepProvider, stepPropertyProvider, actionProvider, actionPropertyProvider, actionEnvProvider, actionExEnvProvider, actionChannelProvider, actionMachineRoleProvider);

        return (service, mocks, processContextGuard);
    }

    private static CreateDeploymentStepCommand BuildCreateCommand(List<int> environments = null, List<int> excludedEnvironments = null, List<int> channels = null)
    {
        return new CreateDeploymentStepCommand
        {
            ProcessId = 1,
            Step = new CreateOrUpdateDeploymentStepModel
            {
                Name = "Deploy",
                StepType = "Action",
                Condition = "Success",
                Actions = new List<CreateOrUpdateDeploymentActionModel>
                {
                    new()
                    {
                        Name = "Run Script",
                        ActionType = "Squid.Script",
                        Environments = environments ?? new List<int>(),
                        ExcludedEnvironments = excludedEnvironments ?? new List<int>(),
                        Channels = channels ?? new List<int>()
                    }
                }
            }
        };
    }
}
