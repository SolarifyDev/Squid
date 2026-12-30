using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Process.Action;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Constants;
using Squid.Message.Events.Deployments.Step;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Requests.Deployments.Process.Step;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Deployments.Process.Step;

public class DeploymentStepServiceTests : IntegrationTestBase<DeploymentStepServiceTests>
{
    public DeploymentStepServiceTests()
        : base("DeploymentStepService", "squid_it_deployment_step_service")
    {
    }

    [Fact]
    public async Task CreateStep_WithProperties_StepIdNotZeroOnProperties()
    {
        var processId = await SeedProcessAsync();

        var result = await Run<IDeploymentStepService, DeploymentStepCreatedEvent>(async service =>
        {
            var command = new CreateDeploymentStepCommand
            {
                ProcessId = processId,
                Step = new CreateOrUpdateDeploymentStepModel
                {
                    Name = "Deploy Step",
                    StepType = "Action",
                    Condition = "Success",
                    StartTrigger = "",
                    PackageRequirement = "",
                    Properties =
                    [
                        new StepPropertyModel { PropertyName = "Squid.Step.TargetRoles", PropertyValue = "web-server" }
                    ]
                }
            };

            return await service.CreateDeploymentStepAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var stepId = result.Data.Id;
        stepId.ShouldBeGreaterThan(0);

        await Run<IDeploymentStepPropertyDataProvider>(async provider =>
        {
            var persisted = await provider.GetDeploymentStepPropertiesByStepIdAsync(stepId, CancellationToken.None).ConfigureAwait(false);

            persisted.Count.ShouldBe(1);
            persisted[0].StepId.ShouldBe(stepId);
            persisted[0].PropertyName.ShouldBe("Squid.Step.TargetRoles");
            persisted[0].PropertyValue.ShouldBe("web-server");
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task CreateStep_WithActions_ActionStepIdNotZero()
    {
        var processId = await SeedProcessAsync();

        var result = await Run<IDeploymentStepService, DeploymentStepCreatedEvent>(async service =>
        {
            var command = new CreateDeploymentStepCommand
            {
                ProcessId = processId,
                Step = new CreateOrUpdateDeploymentStepModel
                {
                    Name = "Deploy Step",
                    StepType = "Action",
                    Condition = "Success",
                    StartTrigger = "",
                    PackageRequirement = "",
                    Actions =
                    [
                        new CreateOrUpdateDeploymentActionModel { Name = "Deploy Containers", ActionType = "Squid.KubernetesDeployContainers" }
                    ]
                }
            };

            return await service.CreateDeploymentStepAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var stepId = result.Data.Id;
        stepId.ShouldBeGreaterThan(0);

        await Run<IDeploymentActionDataProvider>(async provider =>
        {
            var actions = await provider.GetDeploymentActionsByStepIdAsync(stepId, CancellationToken.None).ConfigureAwait(false);

            actions.Count.ShouldBe(1);
            actions[0].StepId.ShouldBe(stepId);
            actions[0].Id.ShouldBeGreaterThan(0);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task CreateStep_WithActionsAndActionProperties_ActionIdNotZeroOnProperties()
    {
        var processId = await SeedProcessAsync();

        var result = await Run<IDeploymentStepService, DeploymentStepCreatedEvent>(async service =>
        {
            var command = new CreateDeploymentStepCommand
            {
                ProcessId = processId,
                Step = new CreateOrUpdateDeploymentStepModel
                {
                    Name = "Deploy Step",
                    StepType = "Action",
                    Condition = "Success",
                    StartTrigger = "",
                    PackageRequirement = "",
                    Actions =
                    [
                        new CreateOrUpdateDeploymentActionModel
                        {
                            Name = "Deploy Containers",
                            ActionType = "Squid.KubernetesDeployContainers",
                            Properties =
                            [
                                new ActionPropertyModel { PropertyName = "Squid.Action.KubernetesContainers.Namespace", PropertyValue = "production" },
                                new ActionPropertyModel { PropertyName = "Squid.Action.KubernetesContainers.DeploymentName", PropertyValue = "my-app" }
                            ]
                        }
                    ]
                }
            };

            return await service.CreateDeploymentStepAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var stepId = result.Data.Id;
        var actionId = result.Data.Actions[0].Id;

        stepId.ShouldBeGreaterThan(0);
        actionId.ShouldBeGreaterThan(0);

        await Run<IDeploymentActionPropertyDataProvider>(async provider =>
        {
            var properties = await provider.GetDeploymentActionPropertiesByActionIdAsync(actionId, CancellationToken.None).ConfigureAwait(false);

            properties.Count.ShouldBe(2);
            properties.ShouldAllBe(p => p.ActionId == actionId);
            properties.ShouldAllBe(p => p.ActionId != 0);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task CreateStep_WithDuplicateActionProperties_DeduplicatesBeforePersisting()
    {
        var processId = await SeedProcessAsync();

        var result = await Run<IDeploymentStepService, DeploymentStepCreatedEvent>(async service =>
        {
            var command = new CreateDeploymentStepCommand
            {
                ProcessId = processId,
                Step = new CreateOrUpdateDeploymentStepModel
                {
                    Name = "Deploy Windows Service",
                    StepType = "Action",
                    Condition = "Success",
                    StartTrigger = "",
                    PackageRequirement = "",
                    Actions =
                    [
                        new CreateOrUpdateDeploymentActionModel
                        {
                            Name = "Deploy Windows Service",
                            ActionType = SpecialVariables.ActionTypes.DeployWindowsService,
                            Properties =
                            [
                                new ActionPropertyModel { PropertyName = "Squid.Action.WindowsService.ServiceName", PropertyValue = "OldService" },
                                new ActionPropertyModel { PropertyName = "squid.action.windowsservice.servicename", PropertyValue = "DemoWindowsService" },
                                new ActionPropertyModel { PropertyName = "Squid.Action.WindowsService.ExecutablePath", PropertyValue = "Demo.WindowsService.exe" }
                            ]
                        }
                    ]
                }
            };

            return await service.CreateDeploymentStepAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var actionId = result.Data.Actions[0].Id;

        await Run<IDeploymentActionPropertyDataProvider>(async provider =>
        {
            var properties = await provider.GetDeploymentActionPropertiesByActionIdAsync(actionId, CancellationToken.None).ConfigureAwait(false);

            properties.Count.ShouldBe(2);
            properties.ShouldContain(p => p.PropertyName == "Squid.Action.WindowsService.ServiceName" && p.PropertyValue == "DemoWindowsService");
            properties.ShouldContain(p => p.PropertyName == "Squid.Action.WindowsService.ExecutablePath" && p.PropertyValue == "Demo.WindowsService.exe");
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task CreateStep_AssignsSequentialStepOrder()
    {
        var processId = await SeedProcessAsync();

        var first = await CreateStepAsync(processId, "Step One");
        var second = await CreateStepAsync(processId, "Step Two");
        var third = await CreateStepAsync(processId, "Step Three");

        first.StepOrder.ShouldBe(1);
        second.StepOrder.ShouldBe(2);
        third.StepOrder.ShouldBe(3);
    }

    [Fact]
    public async Task UpdateStep_ReplacesPropertiesAndActions()
    {
        var processId = await SeedProcessAsync();

        var created = await CreateStepAsync(processId, "Original Step",
            properties: [new StepPropertyModel { PropertyName = "OldProp", PropertyValue = "old" }],
            actions: [new CreateOrUpdateDeploymentActionModel { Name = "Old Action", ActionType = "Squid.Script" }]);

        var stepId = created.Id;
        var actionId = created.Actions[0].Id;

        await Run<IDeploymentStepService>(async service =>
        {
            var command = new UpdateDeploymentStepCommand
            {
                Id = stepId,
                Step = new CreateOrUpdateDeploymentStepModel
                {
                    Name = "Updated Step",
                    StepType = "Action",
                    Condition = "Success",
                    StartTrigger = "",
                    PackageRequirement = "",
                    Properties =
                    [
                        new StepPropertyModel { PropertyName = "NewProp", PropertyValue = "new" }
                    ],
                    Actions =
                    [
                        new CreateOrUpdateDeploymentActionModel { Name = "New Action", ActionType = "Squid.KubernetesDeployContainers" }
                    ]
                }
            };

            await service.UpdateDeploymentStepAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await Run<IDeploymentStepPropertyDataProvider>(async provider =>
        {
            var properties = await provider.GetDeploymentStepPropertiesByStepIdAsync(stepId, CancellationToken.None).ConfigureAwait(false);

            properties.Count.ShouldBe(1);
            properties[0].PropertyName.ShouldBe("NewProp");
            properties[0].StepId.ShouldBe(stepId);
        }).ConfigureAwait(false);

        await Run<IDeploymentActionDataProvider>(async provider =>
        {
            var actions = await provider.GetDeploymentActionsByStepIdAsync(stepId, CancellationToken.None).ConfigureAwait(false);

            actions.Count.ShouldBe(1);
            actions[0].StepId.ShouldBe(stepId);
            actions[0].Id.ShouldBe(actionId);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task UpdateStep_WithExistingActionId_PreservesActionId()
    {
        var processId = await SeedProcessAsync();

        var created = await CreateStepAsync(processId, "Original Step",
            actions:
            [
                new CreateOrUpdateDeploymentActionModel
                {
                    Name = "Original Action",
                    ActionType = "Squid.Script",
                    Properties =
                    [
                        new ActionPropertyModel { PropertyName = "OldProp", PropertyValue = "old" }
                    ]
                }
            ]);

        var stepId = created.Id;
        var actionId = created.Actions[0].Id;

        await Run<IDeploymentStepService>(async service =>
        {
            var command = new UpdateDeploymentStepCommand
            {
                Id = stepId,
                Step = new CreateOrUpdateDeploymentStepModel
                {
                    Name = "Updated Step",
                    StepType = "Action",
                    Condition = "Success",
                    StartTrigger = "",
                    PackageRequirement = "",
                    Actions =
                    [
                        new CreateOrUpdateDeploymentActionModel
                        {
                            Id = actionId,
                            Name = "Updated Action",
                            ActionType = "Squid.KubernetesDeployContainers",
                            Properties =
                            [
                                new ActionPropertyModel { PropertyName = "NewProp", PropertyValue = "new" }
                            ]
                        }
                    ]
                }
            };

            await service.UpdateDeploymentStepAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await Run<IDeploymentActionDataProvider>(async provider =>
        {
            var actions = await provider.GetDeploymentActionsByStepIdAsync(stepId, CancellationToken.None).ConfigureAwait(false);

            actions.Count.ShouldBe(1);
            actions[0].Id.ShouldBe(actionId);
            actions[0].Name.ShouldBe("Updated Action");
            actions[0].ActionType.ShouldBe("Squid.KubernetesDeployContainers");
            actions[0].ActionOrder.ShouldBe(1);
        }).ConfigureAwait(false);

        await Run<IDeploymentActionPropertyDataProvider>(async provider =>
        {
            var properties = await provider.GetDeploymentActionPropertiesByActionIdAsync(actionId, CancellationToken.None).ConfigureAwait(false);

            properties.Count.ShouldBe(1);
            properties[0].PropertyName.ShouldBe("NewProp");
            properties[0].PropertyValue.ShouldBe("new");
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task UpdateStep_WithExistingActionIdAndInsertedAction_CreatesInsertedActionAndPreservesExistingAction()
    {
        var processId = await SeedProcessAsync();

        var created = await CreateStepAsync(processId, "Original Step",
            actions:
            [
                new CreateOrUpdateDeploymentActionModel
                {
                    Name = "Original Action",
                    ActionType = "Squid.Script"
                }
            ]);

        var stepId = created.Id;
        var existingActionId = created.Actions[0].Id;

        await Run<IDeploymentStepService>(async service =>
        {
            var command = new UpdateDeploymentStepCommand
            {
                Id = stepId,
                Step = new CreateOrUpdateDeploymentStepModel
                {
                    Name = "Updated Step",
                    StepType = "Action",
                    Condition = "Success",
                    StartTrigger = "",
                    PackageRequirement = "",
                    Actions =
                    [
                        new CreateOrUpdateDeploymentActionModel
                        {
                            Name = "Inserted Action",
                            ActionType = "Squid.KubernetesDeployContainers"
                        },
                        new CreateOrUpdateDeploymentActionModel
                        {
                            Id = existingActionId,
                            Name = "Existing Action",
                            ActionType = "Squid.Script"
                        }
                    ]
                }
            };

            await service.UpdateDeploymentStepAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await Run<IDeploymentActionDataProvider>(async provider =>
        {
            var actions = await provider.GetDeploymentActionsByStepIdAsync(stepId, CancellationToken.None).ConfigureAwait(false);

            actions.Count.ShouldBe(2);
            actions[0].Id.ShouldNotBe(existingActionId);
            actions[0].Name.ShouldBe("Inserted Action");
            actions[0].ActionOrder.ShouldBe(1);
            actions[1].Id.ShouldBe(existingActionId);
            actions[1].Name.ShouldBe("Existing Action");
            actions[1].ActionOrder.ShouldBe(2);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task UpdateStep_WithExistingActionId_ClearsStaleActionMachineRoles()
    {
        var processId = await SeedProcessAsync();

        var created = await CreateStepAsync(processId, "Original Step",
            actions:
            [
                new CreateOrUpdateDeploymentActionModel
                {
                    Name = "Original Action",
                    ActionType = "Squid.Script"
                }
            ]);

        var stepId = created.Id;
        var actionId = created.Actions[0].Id;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            await builder.CreateActionMachineRolesAsync(actionId, "web-server").ConfigureAwait(false);
        }).ConfigureAwait(false);

        await Run<IDeploymentStepService>(async service =>
        {
            var command = new UpdateDeploymentStepCommand
            {
                Id = stepId,
                Step = new CreateOrUpdateDeploymentStepModel
                {
                    Name = "Updated Step",
                    StepType = "Action",
                    Condition = "Success",
                    StartTrigger = "",
                    PackageRequirement = "",
                    Actions =
                    [
                        new CreateOrUpdateDeploymentActionModel
                        {
                            Id = actionId,
                            Name = "Updated Action",
                            ActionType = "Squid.KubernetesDeployContainers"
                        }
                    ]
                }
            };

            await service.UpdateDeploymentStepAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await Run<IActionMachineRoleDataProvider>(async provider =>
        {
            var roles = await provider.GetActionMachineRolesByActionIdAsync(actionId, CancellationToken.None).ConfigureAwait(false);

            roles.Count.ShouldBe(0);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task UpdateStep_PersistsNameChange()
    {
        var processId = await SeedProcessAsync();
        var created = await CreateStepAsync(processId, "Before");

        await Run<IDeploymentStepService>(async service =>
        {
            var command = new UpdateDeploymentStepCommand
            {
                Id = created.Id,
                Step = new CreateOrUpdateDeploymentStepModel { Name = "After", StepType = "Action", Condition = "Success", StartTrigger = "", PackageRequirement = "" }
            };

            await service.UpdateDeploymentStepAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await Run<IDeploymentStepDataProvider>(async provider =>
        {
            var step = await provider.GetDeploymentStepByIdAsync(created.Id, CancellationToken.None).ConfigureAwait(false);

            step.Name.ShouldBe("After");
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task DeleteMiddleStep_ReindexesSurvivors()
    {
        var processId = await SeedProcessAsync();
        var step1 = await CreateStepAsync(processId, "Step A");
        var step2 = await CreateStepAsync(processId, "Step B");
        var step3 = await CreateStepAsync(processId, "Step C");

        await Run<IDeploymentStepService>(async service =>
        {
            await service.DeleteDeploymentStepsAsync(new DeleteDeploymentStepCommand { Ids = [step2.Id] }, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await Run<IDeploymentStepDataProvider>(async provider =>
        {
            var steps = await provider.GetDeploymentStepsByProcessIdAsync(processId, CancellationToken.None).ConfigureAwait(false);

            steps.Count.ShouldBe(2);
            steps[0].Name.ShouldBe("Step A");
            steps[0].StepOrder.ShouldBe(1);
            steps[1].Name.ShouldBe("Step C");
            steps[1].StepOrder.ShouldBe(2);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task DeleteFirstStep_ReindexesSurvivors()
    {
        var processId = await SeedProcessAsync();
        var step1 = await CreateStepAsync(processId, "Step A");
        var step2 = await CreateStepAsync(processId, "Step B");
        var step3 = await CreateStepAsync(processId, "Step C");

        await Run<IDeploymentStepService>(async service =>
        {
            await service.DeleteDeploymentStepsAsync(new DeleteDeploymentStepCommand { Ids = [step1.Id] }, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await Run<IDeploymentStepDataProvider>(async provider =>
        {
            var steps = await provider.GetDeploymentStepsByProcessIdAsync(processId, CancellationToken.None).ConfigureAwait(false);

            steps.Count.ShouldBe(2);
            steps[0].Name.ShouldBe("Step B");
            steps[0].StepOrder.ShouldBe(1);
            steps[1].Name.ShouldBe("Step C");
            steps[1].StepOrder.ShouldBe(2);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task DeleteMultipleSteps_ReindexesSurvivors()
    {
        var processId = await SeedProcessAsync();
        var step1 = await CreateStepAsync(processId, "Step A");
        var step2 = await CreateStepAsync(processId, "Step B");
        var step3 = await CreateStepAsync(processId, "Step C");
        var step4 = await CreateStepAsync(processId, "Step D");

        await Run<IDeploymentStepService>(async service =>
        {
            await service.DeleteDeploymentStepsAsync(new DeleteDeploymentStepCommand { Ids = [step1.Id, step3.Id] }, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await Run<IDeploymentStepDataProvider>(async provider =>
        {
            var steps = await provider.GetDeploymentStepsByProcessIdAsync(processId, CancellationToken.None).ConfigureAwait(false);

            steps.Count.ShouldBe(2);
            steps[0].Name.ShouldBe("Step B");
            steps[0].StepOrder.ShouldBe(1);
            steps[1].Name.ShouldBe("Step D");
            steps[1].StepOrder.ShouldBe(2);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task ReorderSteps_NormalizesToContiguous()
    {
        var processId = await SeedProcessAsync();
        var step1 = await CreateStepAsync(processId, "Step A");
        var step2 = await CreateStepAsync(processId, "Step B");
        var step3 = await CreateStepAsync(processId, "Step C");

        await Run<IDeploymentStepService>(async service =>
        {
            var command = new ReorderDeploymentStepsCommand
            {
                ProcessId = processId,
                StepOrders =
                [
                    new StepOrderItem { StepId = step1.Id, StepOrder = 10 },
                    new StepOrderItem { StepId = step2.Id, StepOrder = 20 },
                    new StepOrderItem { StepId = step3.Id, StepOrder = 30 }
                ]
            };

            await service.ReorderDeploymentStepsAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await Run<IDeploymentStepDataProvider>(async provider =>
        {
            var steps = await provider.GetDeploymentStepsByProcessIdAsync(processId, CancellationToken.None).ConfigureAwait(false);

            steps.Count.ShouldBe(3);
            steps[0].Name.ShouldBe("Step A");
            steps[0].StepOrder.ShouldBe(1);
            steps[1].Name.ShouldBe("Step B");
            steps[1].StepOrder.ShouldBe(2);
            steps[2].Name.ShouldBe("Step C");
            steps[2].StepOrder.ShouldBe(3);
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task ReorderSteps_ReversesOrder()
    {
        var processId = await SeedProcessAsync();
        var step1 = await CreateStepAsync(processId, "Step A");
        var step2 = await CreateStepAsync(processId, "Step B");
        var step3 = await CreateStepAsync(processId, "Step C");

        await Run<IDeploymentStepService>(async service =>
        {
            var command = new ReorderDeploymentStepsCommand
            {
                ProcessId = processId,
                StepOrders =
                [
                    new StepOrderItem { StepId = step3.Id, StepOrder = 1 },
                    new StepOrderItem { StepId = step2.Id, StepOrder = 2 },
                    new StepOrderItem { StepId = step1.Id, StepOrder = 3 }
                ]
            };

            await service.ReorderDeploymentStepsAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await Run<IDeploymentStepDataProvider>(async provider =>
        {
            var steps = await provider.GetDeploymentStepsByProcessIdAsync(processId, CancellationToken.None).ConfigureAwait(false);

            steps.Count.ShouldBe(3);
            steps[0].Name.ShouldBe("Step C");
            steps[0].StepOrder.ShouldBe(1);
            steps[1].Name.ShouldBe("Step B");
            steps[1].StepOrder.ShouldBe(2);
            steps[2].Name.ShouldBe("Step A");
            steps[2].StepOrder.ShouldBe(3);
        }).ConfigureAwait(false);
    }

    // ── Reading the steps of a process ──

    [Fact]
    public async Task ListSteps_GivesEveryStepAndActionItsOwnRelatedData()
    {
        var processId = await SeedProcessAsync();
        var (environments, channels) = await SeedEnvironmentsAndChannelsAsync().ConfigureAwait(false);

        await CreateStepAsync(processId, "web", [Role("web-server")], [RelatedAction("deploy", "a", environments[..2], environments[2..3], channels[..1]), RelatedAction("verify", "b", [], [], [])]).ConfigureAwait(false);
        await CreateStepAsync(processId, "database", [Role("db-server")], [RelatedAction("migrate", "c", environments[3..], [], channels[1..])]).ConfigureAwait(false);
        await CreateStepAsync(processId, "empty").ConfigureAwait(false);

        var steps = await ListStepsAsync(processId).ConfigureAwait(false);

        steps.Select(s => (s.Name, string.Join(",", s.Properties.Select(p => p.PropertyValue)))).ShouldBe([("web", "web-server"), ("database", "db-server"), ("empty", "")]);
        steps.SelectMany(s => s.Actions, (step, action) => $"{step.Name}/{action.Name} body={action.Properties.Single().PropertyValue} in={string.Join(",", action.Environments)} not={string.Join(",", action.ExcludedEnvironments)} channels={string.Join(",", action.Channels)}").ShouldBe(
        [
            $"web/deploy body=a in={environments[0]},{environments[1]} not={environments[2]} channels={channels[0]}",
            "web/verify body=b in= not= channels=",
            $"database/migrate body=c in={environments[3]} not= channels={channels[1]},{channels[2]}"
        ]);
    }

    // The context guard loads the process and its project once, then paging and related data take eight queries.
    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task ListSteps_CostsTheSameQueries_HoweverManyStepsThereAre(int stepCount)
    {
        var processId = await SeedProcessAsync();
        var (environments, channels) = await SeedEnvironmentsAndChannelsAsync().ConfigureAwait(false);
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString())).ConfigureAwait(false);
        var capture = new SqlCapture();

        for (var i = 0; i < stepCount; i++)
            await CreateStepAsync(processId, $"step-{i}", [Role("web-server")], [RelatedAction("one", "a", environments[..1], environments[1..], channels), RelatedAction("two", "b", environments[..1], environments[1..], channels)]).ConfigureAwait(false);

        var steps = await ListStepsAsync(processId, capture.Registration(connectionString)).ConfigureAwait(false);

        steps.Count.ShouldBe(stepCount);
        capture.Commands[0].ShouldContain("FROM deployment_process ");
        capture.Commands[1].ShouldContain("FROM project ");
        capture.Commands.Skip(2).Count().ShouldBe(8, string.Join("\n---\n", capture.Commands));
    }

    private async Task<List<DeploymentStepDto>> ListStepsAsync(int processId, Action<ContainerBuilder> registration = null)
    {
        var response = default(ListDeploymentStepsResponse);

        await Run<IDeploymentStepService>(async service => response = await service.ListDeploymentStepsAsync(new ListDeploymentStepsRequest { ProcessId = processId, Skip = 0, Take = 100 }, CancellationToken.None).ConfigureAwait(false), registration).ConfigureAwait(false);

        return response.Data.Items;
    }

    private async Task<(List<int> Environments, List<int> Channels)> SeedEnvironmentsAndChannelsAsync()
    {
        var environments = new List<int>();
        var channels = new List<int>();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var lifecycle = await builder.CreateLifecycleAsync().ConfigureAwait(false);
            var group = await builder.CreateProjectGroupAsync().ConfigureAwait(false);
            var variables = await builder.CreateVariableSetAsync().ConfigureAwait(false);
            var project = await builder.CreateProjectAsync(variables.Id, 0, group.Id, lifecycle.Id).ConfigureAwait(false);

            for (var i = 0; i < 4; i++) environments.Add((await builder.CreateEnvironmentAsync($"Environment {i}").ConfigureAwait(false)).Id);
            for (var i = 0; i < 3; i++) channels.Add((await builder.CreateChannelAsync(project.Id, lifecycle.Id, $"Channel {i}").ConfigureAwait(false)).Id);
        }).ConfigureAwait(false);

        return (environments, channels);
    }

    private static StepPropertyModel Role(string role) => new() { PropertyName = "Squid.Step.TargetRoles", PropertyValue = role };

    private static CreateOrUpdateDeploymentActionModel RelatedAction(string name, string body, List<int> environments, List<int> excludedEnvironments, List<int> channels) => new() { Name = name, ActionType = SpecialVariables.ActionTypes.Script, Properties = [new ActionPropertyModel { PropertyName = SpecialVariables.Action.ScriptBody, PropertyValue = body }], Environments = environments, ExcludedEnvironments = excludedEnvironments, Channels = channels };

    // ── Spec warnings (a caller that is not an AI agent: no HTTP request, as for the import and publishing) ──

    [Fact]
    public async Task CreateStep_AliasTypeAndSpecIssues_SavesTheCanonicalType_KeepsEveryProperty_AndAnswersWarnings()
    {
        var processId = await SeedProcessAsync();
        var action = SpecAction(SpecialVariables.ActionTypeAliases.ManualIntervention, (SpecialVariables.Action.ManualInstructions, "Check"), ("Squid.Action.Manual.BlockDeployments", "True"));

        var created = await Run<IDeploymentStepService, DeploymentStepCreatedEvent>(service => service.CreateDeploymentStepAsync(new CreateDeploymentStepCommand { ProcessId = processId, Step = SpecStep("aliased", action) }, CancellationToken.None)).ConfigureAwait(false);

        created.Data.Actions.ShouldHaveSingleItem().ActionType.ShouldBe(SpecialVariables.ActionTypes.Manual);
        var warning = created.Warnings.ShouldHaveSingleItem();

        (warning.Field, warning.Key).ShouldBe(("Step.Actions[0].Properties[1].PropertyName", "Squid.Action.Manual.BlockDeployments"));
        warning.Message.ShouldStartWith("Squid.Manual does not read 'Squid.Action.Manual.BlockDeployments'.");

        var persisted = await PersistedActionAsync(created.Data.Id).ConfigureAwait(false);

        persisted.Type.ShouldBe(SpecialVariables.ActionTypes.Manual);
        persisted.Properties.ShouldBe([(SpecialVariables.Action.ManualInstructions, "Check"), ("Squid.Action.Manual.BlockDeployments", "True")], ignoreOrder: true);
    }

    [Fact]
    public async Task UpdateInlineScript_KeepsDeletedFeed_ButCannotReuseItOnAnInsertedAction()
    {
        var processId = await SeedProcessAsync();
        var step = await CreateStepAsync(processId, "old", actions: [SpecAction(SpecialVariables.ActionTypes.Script, (SpecialVariables.Action.ScriptBody, "echo old"))]);
        const string staleFeed = "999999";
        await Run<IDeploymentActionDataProvider, IRepository, IUnitOfWork>(async (actions, repository, unitOfWork) =>
        {
            var action = (await actions.GetDeploymentActionsByStepIdAsync(step.Id)).Single();
            await new TestDataBuilder(repository, unitOfWork).CreateActionPropertiesAsync(action.Id, (SpecialVariables.Action.PackageFeedId, staleFeed));
        });

        var update = SpecAction(SpecialVariables.ActionTypes.Script, (SpecialVariables.Action.ScriptBody, "echo new"), (SpecialVariables.Action.PackageFeedId, staleFeed));
        await Run<IDeploymentStepService>(service => service.UpdateDeploymentStepAsync(new UpdateDeploymentStepCommand { Id = step.Id, Step = SpecStep("renamed", update) }, CancellationToken.None));

        var persisted = await PersistedActionAsync(step.Id);
        persisted.Properties.ShouldContain((SpecialVariables.Action.ScriptBody, "echo new"));
        persisted.Properties.ShouldContain((SpecialVariables.Action.PackageFeedId, staleFeed));
        await Should.ThrowAsync<DeploymentValidationException>(() => Run<IDeploymentStepService>(service => service.InsertActionAsync(step.Id, update, 1, CancellationToken.None)));
    }

    [Fact]
    public async Task UpdateStep_AliasTypeAndABadValue_SavesTheCanonicalTypeAndTheValue_AndAnswersWarnings()
    {
        var processId = await SeedProcessAsync();
        var step = await CreateStepAsync(processId, "to-update", actions: [SpecAction(SpecialVariables.ActionTypes.Script, (SpecialVariables.Action.ScriptBody, "echo"))]).ConfigureAwait(false);
        var update = SpecAction(SpecialVariables.ActionTypeAliases.KubernetesKustomize, ("Squid.Action.Kubernetes.ServerSideApply.Enabled", "enabled"));

        var updated = await Run<IDeploymentStepService, DeploymentStepUpdatedEvent>(service => service.UpdateDeploymentStepAsync(new UpdateDeploymentStepCommand { Id = step.Id, Step = SpecStep("to-update", update) }, CancellationToken.None)).ConfigureAwait(false);

        updated.Warnings.ShouldHaveSingleItem().Field.ShouldBe("Step.Actions[0].Properties[0].PropertyValue");

        var persisted = await PersistedActionAsync(step.Id).ConfigureAwait(false);

        persisted.Type.ShouldBe(SpecialVariables.ActionTypes.KubernetesKustomize);
        persisted.Properties.ShouldBe([("Squid.Action.Kubernetes.ServerSideApply.Enabled", "enabled")]);
    }

    [Fact]
    public async Task InsertAction_AliasType_IsSavedAsTheCanonicalType()
    {
        var processId = await SeedProcessAsync();
        var step = await CreateStepAsync(processId, "insert-into").ConfigureAwait(false);

        await Run<IDeploymentStepService, int>(service => service.InsertActionAsync(step.Id, SpecAction(SpecialVariables.ActionTypeAliases.IIS), 1, CancellationToken.None)).ConfigureAwait(false);

        (await PersistedActionAsync(step.Id).ConfigureAwait(false)).Type.ShouldBe(SpecialVariables.ActionTypes.DeployToIISWebSite);
    }

    [Fact]
    public async Task CreateStep_MatchingItsSpec_HasNoWarnings()
    {
        var processId = await SeedProcessAsync();

        var created = await Run<IDeploymentStepService, DeploymentStepCreatedEvent>(service => service.CreateDeploymentStepAsync(new CreateDeploymentStepCommand { ProcessId = processId, Step = SpecStep("clean", SpecAction(SpecialVariables.ActionTypes.Script, (SpecialVariables.Action.ScriptBody, "echo"))) }, CancellationToken.None)).ConfigureAwait(false);

        created.Warnings.ShouldBeNull();
    }

    private async Task<(string Type, List<(string, string)> Properties)> PersistedActionAsync(int stepId)
    {
        var result = default((string, List<(string, string)>));

        await Run<IDeploymentActionDataProvider, IDeploymentActionPropertyDataProvider>(async (actions, properties) =>
        {
            var action = (await actions.GetDeploymentActionsByStepIdAsync(stepId, CancellationToken.None).ConfigureAwait(false)).Single();
            var values = await properties.GetDeploymentActionPropertiesByActionIdAsync(action.Id, CancellationToken.None).ConfigureAwait(false);

            result = (action.ActionType, values.Select(v => (v.PropertyName, v.PropertyValue)).ToList());
        }).ConfigureAwait(false);

        return result;
    }

    private static CreateOrUpdateDeploymentStepModel SpecStep(string name, CreateOrUpdateDeploymentActionModel action) => new() { Name = name, StepType = "Action", Condition = "Success", StartTrigger = "", PackageRequirement = "", Actions = [action] };

    private static CreateOrUpdateDeploymentActionModel SpecAction(string actionType, params (string Key, string Value)[] properties) => new() { Name = "action", ActionType = actionType, Properties = properties.Select(p => new ActionPropertyModel { PropertyName = p.Key, PropertyValue = p.Value }).ToList() };

    private async Task<int> SeedProcessAsync()
    {
        var process = default(Squid.Core.Persistence.Entities.Deployments.DeploymentProcess);

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            process = await builder.CreateProjectDeploymentProcessAsync("Deployment Step Project")
                .ConfigureAwait(false);
        }).ConfigureAwait(false);

        return process!.Id;
    }

    private async Task<DeploymentStepDto> CreateStepAsync(
        int processId,
        string name,
        List<StepPropertyModel> properties = null,
        List<CreateOrUpdateDeploymentActionModel> actions = null)
    {
        var result = await Run<IDeploymentStepService, DeploymentStepCreatedEvent>(async service =>
        {
            var command = new CreateDeploymentStepCommand
            {
                ProcessId = processId,
                Step = new CreateOrUpdateDeploymentStepModel
                {
                    Name = name,
                    StepType = "Action",
                    Condition = "Success",
                    StartTrigger = "",
                    PackageRequirement = "",
                    Properties = properties ?? [],
                    Actions = actions ?? []
                }
            };

            return await service.CreateDeploymentStepAsync(command, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);

        return result.Data;
    }
}
