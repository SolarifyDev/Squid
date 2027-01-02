using System.Text.Json;
using Squid.Core.Services.Identity;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.UnitTests.Services.ProjectTriggers;

public class DeploymentTargetTriggerHandlerTests
{
    [Theory]
    [InlineData(DeploymentTargetTriggerConfiguration.MachineCreated)]
    [InlineData(DeploymentTargetTriggerConfiguration.MachineDeploymentRelatedPropertyModified)]
    [InlineData(DeploymentTargetTriggerConfiguration.MachineDisabled)]
    [InlineData(DeploymentTargetTriggerConfiguration.MachineFoundUnavailable)]
    public async Task AdditionalCategoriesRequireExplicitSelection(string category)
    {
        var handler = new DeploymentTargetTriggerHandler(Mock.Of<IProjectTriggerAccess>(), Mock.Of<ICurrentUser>(), Mock.Of<IDeploymentTargetAutoDeploy>());
        var observation = Observation(category);

        var defaults = await handler.EvaluateAsync(Definition(), observation, null, default);
        defaults.Occurrences.ShouldBeEmpty();

        var selected = Definition(category);
        await handler.ValidateAsync(selected, default);
        var match = await handler.EvaluateAsync(selected, observation, null, default);
        var occurrence = match.Occurrences.ShouldHaveSingleItem();
        occurrence.Action.EnvironmentId.ShouldBe(9);
        occurrence.Action.SpecificMachineIds.ShouldHaveSingleItem().ShouldBe(52);
    }

    [Fact]
    public async Task OneChangeWithMultipleMatchingCategoriesCreatesOneOccurrence()
    {
        var handler = new DeploymentTargetTriggerHandler(Mock.Of<IProjectTriggerAccess>(), Mock.Of<ICurrentUser>(), Mock.Of<IDeploymentTargetAutoDeploy>());
        var observation = Observation(DeploymentTargetTriggerConfiguration.MachineCreated, DeploymentTargetTriggerConfiguration.MachineFoundHealthy);

        var defaults = await handler.EvaluateAsync(Definition(), observation, null, default);
        var selected = await handler.EvaluateAsync(Definition(
            DeploymentTargetTriggerConfiguration.MachineCreated, DeploymentTargetTriggerConfiguration.MachineFoundHealthy),
            observation, null, default);

        defaults.Occurrences.ShouldHaveSingleItem();
        selected.Occurrences.ShouldHaveSingleItem();
    }

    private static ProjectTriggerDefinition Definition(params string[] categories) => new(
        17, 1, ProjectTriggerTypes.DeploymentTarget, ProjectTriggerActions.AutoDeploy,
        JsonSerializer.Serialize(new DeploymentTargetTriggerConfiguration
        {
            SchemaVersion = 1, EnvironmentIds = [9], Tags = ["WEB"], EventCategories = categories
        }));

    private static TriggerObservation Observation(params string[] categories) => new(
        DeploymentTargetTriggerConfiguration.MachineBecameAvailable,
        JsonSerializer.Serialize(new
        {
            eventId = 71, eventType = DeploymentTargetTriggerConfiguration.MachineBecameAvailable,
            spaceId = 1, machineId = 52, environmentIds = "[9]", tags = """["web"]""", eventCategories = categories
        }), DateTimeOffset.UtcNow);
}
