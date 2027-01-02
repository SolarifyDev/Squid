using System.Linq;
using System.Text.Json;
using FluentValidation;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.Catalog;
using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Core.Services.ProjectTriggers.ExternalFeed;
using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Core.Services.ProjectTriggers.Scheduled;
using Squid.Core.Settings.Git;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Requests;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.UnitTests.Services.ProjectTriggers.Catalog;

public class ProjectTriggerTypeCatalogServiceTests
{
    private readonly ProjectTriggerTypeCatalogService _service = CreateService();

    [Fact]
    public void List_ReturnsAllRegisteredCapabilities_AndFiltersByTriggerType()
    {
        var all = _service.List(new ListProjectTriggerTypesRequest { Take = PagedRequest.MaxTake });

        all.TotalCount.ShouldBe(6);
        all.Items.Select(i => (i.TriggerType, i.ActionType)).ShouldBe(
        [
            (ProjectTriggerTypes.DeploymentTarget, ProjectTriggerActions.AutoDeploy),
            (ProjectTriggerTypes.ExternalFeed, ProjectTriggerActions.CreateRelease),
            (ProjectTriggerTypes.GitRepository, ProjectTriggerActions.CreateRelease),
            (ProjectTriggerTypes.Scheduled, ProjectTriggerActions.DeployLatestRelease),
            (ProjectTriggerTypes.Scheduled, ProjectTriggerActions.DeployLatestReleaseToEnvironment),
            (ProjectTriggerTypes.Scheduled, ProjectTriggerActions.DeployNewRelease)
        ]);

        var scheduled = _service.List(new ListProjectTriggerTypesRequest { TriggerType = "scheduled" });

        scheduled.TotalCount.ShouldBe(3);
        scheduled.Items.ShouldAllBe(i => i.TriggerType == ProjectTriggerTypes.Scheduled);
    }

    [Theory]
    [InlineData(-1, 10)]
    [InlineData(0, 0)]
    [InlineData(0, PagedRequest.MaxTake + 1)]
    public void List_RejectsInvalidPagingBounds(int skip, int take)
    {
        Should.Throw<ValidationException>(() => _service.List(new ListProjectTriggerTypesRequest { Skip = skip, Take = take }));
    }

    [Theory]
    [InlineData("scheduled", "deploynewrelease", ProjectTriggerTypes.Scheduled, ProjectTriggerActions.DeployNewRelease)]
    [InlineData("Scheduled", "DeployLatestRelease", ProjectTriggerTypes.Scheduled, ProjectTriggerActions.DeployLatestRelease)]
    [InlineData("Scheduled", "DeployLatestReleaseToEnvironment", ProjectTriggerTypes.Scheduled, ProjectTriggerActions.DeployLatestReleaseToEnvironment)]
    [InlineData("deploymenttarget", "autodeploy", ProjectTriggerTypes.DeploymentTarget, ProjectTriggerActions.AutoDeploy)]
    [InlineData("externalfeed", "createrelease", ProjectTriggerTypes.ExternalFeed, ProjectTriggerActions.CreateRelease)]
    [InlineData("gitrepository", "createrelease", ProjectTriggerTypes.GitRepository, ProjectTriggerActions.CreateRelease)]
    public void Get_MatchesIgnoringCase(string triggerType, string actionType, string expectedTriggerType, string expectedActionType)
    {
        var spec = _service.Get(triggerType, actionType);

        spec.ShouldNotBeNull();
        spec.TriggerType.ShouldBe(expectedTriggerType);
        spec.ActionType.ShouldBe(expectedActionType);
        spec.SchemaVersion.ShouldBe(1);
        spec.RequiredPermissions.ShouldContain("ProjectEdit");
        spec.RequiredPermissions.ShouldContain("ProjectView");
        spec.Fields.ShouldNotBeEmpty();
        spec.ConfigurationSchema.ShouldNotBeNull();
        spec.ConfigurationSchema.Value.ValueKind.ShouldBe(JsonValueKind.Object);
        spec.ConfigurationSchema.Value.GetRawText().ShouldNotContain("$ref");
    }

    [Theory]
    [InlineData(null, "AutoDeploy")]
    [InlineData("Scheduled", "")]
    [InlineData("Unknown", "AutoDeploy")]
    [InlineData("GitRepository", "AutoDeploy")]
    public void Get_ReturnsNullForUnknownOrUnregisteredCapability(string triggerType, string actionType)
    {
        _service.Get(triggerType, actionType).ShouldBeNull();
    }

    // Guard: every handler in Squid.Core is covered here, every registered capability has a descriptor, and every example validates against the real handler.
    [Fact]
    public async Task EveryRegisteredCapability_HasADescriptor_AndEveryExampleValidatesAgainstItsHandler()
    {
        var handlerTypes = typeof(IProjectTriggerHandler).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IProjectTriggerHandler).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        handlerTypes.ShouldBe(
        [
            typeof(DeploymentTargetTriggerHandler),
            typeof(ExternalFeedTriggerHandler),
            typeof(GitRepositoryTriggerHandler),
            typeof(ScheduledDeploymentTriggerHandler)
        ],
        "register any new IProjectTriggerHandler in this guard and add a matching IProjectTriggerTypeDescriptor");

        var descriptorTypes = typeof(IProjectTriggerTypeDescriptor).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IProjectTriggerTypeDescriptor).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        descriptorTypes.ShouldBe(
        [
            typeof(DeploymentTargetTriggerTypeDescriptor),
            typeof(ExternalFeedTriggerTypeDescriptor),
            typeof(GitRepositoryTriggerTypeDescriptor),
            typeof(ScheduledDeploymentTriggerTypeDescriptor)
        ]);

        var handlers = new IProjectTriggerHandler[]
        {
            CreateScheduledHandler(),
            CreateDeploymentTargetHandler(),
            CreateExternalFeedHandler(),
            CreateGitRepositoryHandler()
        };
        var registry = new ProjectTriggerRegistry(handlers);

        foreach (var capability in registry.Capabilities)
        {
            var spec = _service.Get(capability.TriggerType, capability.ActionType);

            spec.ShouldNotBeNull($"missing descriptor for {capability}");
            spec.RequiredPermissions.ShouldContain("ProjectEdit");
            spec.RequiredPermissions.ShouldContain("ProjectView");
            spec.Examples.ShouldNotBeEmpty();

            if (capability.TriggerType == ProjectTriggerTypes.Scheduled)
                spec.Fields.Single(f => f.Path == "schedule.every").Default.ShouldBeNull();

            var allExamples = spec.Examples.Select(e => e.Configuration).Append(spec.Example).ToList();

            foreach (var example in allExamples)
            {
                example.ShouldNotBeNull();
                var json = example.Value.GetRawText();

                ProjectTriggerConfiguration.Validate(json);

                var handler = registry.Resolve(capability.TriggerType, capability.ActionType);
                var scope = await handler.ValidateAsync(new ProjectTriggerDefinition(1, 1, capability.TriggerType, capability.ActionType, json), CancellationToken.None);

                scope.ShouldNotBeNull();

                if (capability.TriggerType == ProjectTriggerTypes.Scheduled)
                {
                    var config = ScheduledDeploymentTriggerHandler.ReadConfiguration(json);
                    new ScheduledDeploymentClock(config).Next(new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero)).ShouldNotBeNull();
                }
                else if (capability.TriggerType == ProjectTriggerTypes.DeploymentTarget)
                {
                    DeploymentTargetTriggerHandler.ReadConfiguration(json).ShouldNotBeNull();
                }
            }
        }
    }

    [Fact]
    public void DuplicateDescriptorRegistration_ThrowsInvalidOperationException()
    {
        var registry = new ProjectTriggerRegistry([CreateScheduledHandler(), CreateDeploymentTargetHandler()]);

        Should.Throw<InvalidOperationException>(() =>
            new ProjectTriggerTypeCatalogService(registry, [new DeploymentTargetTriggerTypeDescriptor(), new DeploymentTargetTriggerTypeDescriptor()]));
    }

    private static ProjectTriggerTypeCatalogService CreateService()
    {
        var registry = new ProjectTriggerRegistry(
        [
            CreateScheduledHandler(),
            CreateDeploymentTargetHandler(),
            CreateExternalFeedHandler(),
            CreateGitRepositoryHandler()
        ]);

        return new ProjectTriggerTypeCatalogService(
            registry,
            [
                new ScheduledDeploymentTriggerTypeDescriptor(),
                new DeploymentTargetTriggerTypeDescriptor(),
                new ExternalFeedTriggerTypeDescriptor(),
                new GitRepositoryTriggerTypeDescriptor()
            ]);
    }

    private static ScheduledDeploymentTriggerHandler CreateScheduledHandler()
    {
        var data = new Mock<ITriggerActionDataProvider>();
        data.Setup(d => d.IsFirstPhaseEnvironmentAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        return new ScheduledDeploymentTriggerHandler(data.Object, Mock.Of<ITriggerDeploymentHistory>(), Mock.Of<ITriggerReleasePackageResolver>());
    }

    private static DeploymentTargetTriggerHandler CreateDeploymentTargetHandler() =>
        new(Mock.Of<IProjectTriggerAccess>(), Mock.Of<Squid.Core.Services.Identity.ICurrentUser>(), Mock.Of<IDeploymentTargetAutoDeploy>());

    private static ExternalFeedTriggerHandler CreateExternalFeedHandler() =>
        new(Mock.Of<ITriggerReleasePackageResolver>(), Mock.Of<IExternalFeedDataProvider>(), Mock.Of<IExternalFeedPackageVersionService>());

    private static GitRepositoryTriggerHandler CreateGitRepositoryHandler() =>
        new(Mock.Of<IGitRepositoryClient>(), Mock.Of<ITriggerReleasePackageResolver>(), new GitSourceSetting());
}
