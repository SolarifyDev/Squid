using System.Linq;
using Mediator.Net;
using Mediator.Net.Contracts;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Commands.Deployments.ProjectGroup;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Apps;

/// <summary>Where an app goes when the person named only a server: the environment, role, targets and inputs handed to publishing.</summary>
public class AppPublishServiceTests
{
    private const int SpaceId = 3;
    private const int ServerId = 41;
    private const int AppId = 7;

    private readonly Mock<IAppPlacementDataProvider> _data = new();
    private readonly Mock<IPublishedProjectDataProvider> _projects = new();
    private readonly Mock<IPublishService> _publishing = new();
    private readonly Mock<IResourceScopeFilter> _scope = new();
    private readonly Mock<IMediator> _mediator = new();
    private readonly Machine _server = AppServerRulesTests.Server(ServerId);
    private PublishPackageCommand _published;
    private PublishPlacement _placement;

    public AppPublishServiceTests()
    {
        _data.Setup(d => d.FindMachineAsync(SpaceId, ServerId, It.IsAny<CancellationToken>())).ReturnsAsync(_server);
        _projects.Setup(p => p.FirstLifecycleIdAsync(SpaceId, 5, It.IsAny<CancellationToken>())).ReturnsAsync(60);
        _projects.Setup(p => p.FirstProjectGroupIdAsync(SpaceId, It.IsAny<CancellationToken>())).ReturnsAsync(50);
        _publishing.Setup(p => p.PublishAsync(It.IsAny<PublishPackageCommand>(), It.IsAny<PublishPlacement>(), It.IsAny<CancellationToken>()))
            .Callback<PublishPackageCommand, PublishPlacement, CancellationToken>((c, p, _) => (_published, _placement) = (c, p))
            .ReturnsAsync(new PublishPackageResponseData { ProjectId = AppId, ReleaseId = 700, DeploymentId = 800, TaskId = 900 });
    }

    private Task<PublishAppResponseData> PublishAsync(PublishAppCommand command) => new AppPublishService(_data.Object, _projects.Object, _publishing.Object, new AppPackageGuard(Mock.Of<IAppPackageDataProvider>(), _projects.Object, _scope.Object), _mediator.Object).PublishAsync(command, CancellationToken.None);

    private static PublishAppCommand NewApp() => new() { SpaceId = SpaceId, Name = "Shop", MachineId = ServerId, PackageId = "acme.shop", Version = "1.0.0" };

    private static PublishAppCommand NewVersion(int? machineId = null) => new() { SpaceId = SpaceId, ProjectId = AppId, MachineId = machineId, PackageId = "acme.shop", Version = "1.0.1" };

    private void ExistingApp(string deploymentJson = """{"SpecificMachineIds":[41]}""")
    {
        var marker = new PublishedProjectMarker("acme.shop", "static-site", "hash").ToJson(null);

        _data.Setup(d => d.FindAppAsync(SpaceId, AppId, It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = AppId, Name = "Shop", Json = marker, DeploymentProcessId = 70, VariableSetId = 71 });
        _data.Setup(d => d.GetRolesAsync(70, It.IsAny<CancellationToken>())).ReturnsAsync(["frontend"]);

        if (deploymentJson != null) _data.Setup(d => d.FindLastDeploymentAsync(AppId, It.IsAny<CancellationToken>())).ReturnsAsync(new Deployment { Id = 1, EnvironmentId = 6, Json = deploymentJson });
    }

    [Fact]
    public async Task ANewApp_GoesToTheChosenServerOnly_InItsEnvironment_ByARoleItHas_WithNoPortToChoose()
    {
        var result = await PublishAsync(NewApp());

        _published.ShouldSatisfyAllConditions(c => c.SpaceId.ShouldBe(SpaceId), c => c.PackageId.ShouldBe("acme.shop"), c => c.Version.ShouldBe("1.0.0"), c => c.ProjectName.ShouldBe("Shop"), c => c.EnvironmentId.ShouldBe(5), c => c.LifecycleId.ShouldBe(60), c => c.TargetRoles.ShouldBe(["web"]), c => c.Inputs.ShouldBeEmpty());
        (_placement.MachineIds.Single(), _placement.ProjectId).ShouldBe((ServerId, null));
        result.ShouldSatisfyAllConditions(r => r.ProjectId.ShouldBe(AppId), r => r.EnvironmentId.ShouldBe(5), r => r.DeploymentId.ShouldBe(800), r => r.TaskId.ShouldBe(900));
        _mediator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ANewApp_StartsInTheFirstOfTheServersEnvironments_AnAppCanStartIn()
    {
        _server.EnvironmentIds = DeploymentTargetFinder.SerializeIds([4, 5, 6]);

        await PublishAsync(NewApp());

        _published.EnvironmentId.ShouldBe(5, "no lifecycle starts in 4");
    }

    [Fact]
    public async Task WhatThePersonChanged_IsPassedOn()
    {
        var command = NewApp();

        command.ContainerPort = 3000;
        command.HealthPath = "/healthz";
        command.KeepFolder = "/data";
        command.Database = "postgresql";
        command.DatabaseVariable = "DB_URL";

        await PublishAsync(command);

        _published.Inputs.ShouldBe(new Dictionary<string, string> { ["containerPort"] = "3000", ["healthPath"] = "/healthz", ["keepFolder"] = "/data", ["database"] = "postgresql", ["databaseVariable"] = "DB_URL" }, ignoreOrder: true);
    }

    // Publishing remembers the folder; an empty one is an answer of its own.
    [Theory]
    [InlineData(null, false)]
    [InlineData("", true)]
    public async Task TheKeptFolder_IsPassedOnOnlyWhenItWasSaid(string given, bool said)
    {
        ExistingApp();
        var command = NewVersion();
        command.KeepFolder = command.Database = given;

        await PublishAsync(command);

        _published.Inputs.TryGetValue("keepFolder", out var passed).ShouldBe(said);
        passed.ShouldBe(given);
        _published.Inputs.ContainsKey("database").ShouldBe(said);
    }

    [Fact]
    public async Task ANewVersion_GoesWhereTheAppRuns_WithTheRolesAndSettingsItHas()
    {
        ExistingApp();
        Stored("hostPort", "8080");
        Stored("healthPath", "/up");

        await PublishAsync(NewVersion());

        _published.ShouldSatisfyAllConditions(c => c.EnvironmentId.ShouldBe(6), c => c.TargetRoles.ShouldBe(["frontend"]), c => c.Inputs.ShouldBe(new Dictionary<string, string> { ["hostPort"] = "8080", ["healthPath"] = "/up" }, ignoreOrder: true));
        (_placement.MachineIds.Single(), _placement.ProjectId).ShouldBe((ServerId, AppId), "it goes to this app or nowhere");
    }

    [Fact]
    public async Task ANewVersionOfAnAppPublishedByRole_GoesToAllItsTargetsAgain()
    {
        ExistingApp("{}");

        await PublishAsync(NewVersion());

        _placement.MachineIds.ShouldBeEmpty();
        _published.TargetRoles.ShouldBe(["frontend"]);
    }

    [Fact]
    public async Task AnAppWhoseFirstPublishNeverGotADeployment_TakesTheChosenServer()
    {
        ExistingApp(deploymentJson: null);

        await PublishAsync(NewVersion(ServerId));

        _placement.MachineIds.ShouldBe([ServerId]);
        _published.EnvironmentId.ShouldBe(5);
    }

    [Fact]
    public async Task ANewVersion_CannotMoveToAnotherServer()
    {
        ExistingApp();

        await ShouldRefuseAsync<AppServerChangeException>(NewVersion(machineId: 42));
    }

    [Fact]
    public async Task ANewVersion_FromAnotherPackage_IsRefused()
    {
        ExistingApp();

        var command = NewVersion();

        command.PackageId = "other";

        await ShouldRefuseAsync<RecipeInputInvalidException>(command);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]    // the refusal is the same, but the app's name stays with those who may see it
    public async Task ANewApp_FromAPackageThatIsAlreadyOne_IsRefused_SoItsRunningVersionIsNotReplaced(bool callerSeesIt)
    {
        _scope.Setup(f => f.FilterAsync(It.IsAny<IEnumerable<Project>>(), It.IsAny<CancellationToken>())).ReturnsAsync((IEnumerable<Project> found, CancellationToken _) => callerSeesIt ? found.ToList() : []);
        _projects.Setup(p => p.FindByPackageAsync(SpaceId, "acme.shop", It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = AppId, Name = "Shop" });

        var refusal = await ShouldRefuseAsync<AppAlreadyExistsException>(NewApp());

        refusal.AppName.ShouldBe(callerSeesIt ? "Shop" : null);
        refusal.Message.Contains("Shop", StringComparison.Ordinal).ShouldBe(callerSeesIt);
    }

    [Fact]
    public async Task AProjectPublishingDidNotMake_IsNoApp()
    {
        await ShouldRefuseAsync<DeploymentEntityNotFoundException>(NewVersion());
    }

    [Fact]
    public async Task AServerThatCannotRunApps_IsRefused_WithThePlainReason()
    {
        _server.IsDisabled = true;

        (await ShouldRefuseAsync<AppServerNotUsableException>(NewApp())).Reason.ShouldContain("turned off");
    }

    [Theory]
    [InlineData(false, false, 1, 1)]
    [InlineData(true, false, 0, 1)]
    [InlineData(false, true, 1, 0)]
    public async Task ASpaceThatHasNoGroupOrLifecycle_GetsWhatIsMissing_ThroughMessagesThatCheckPermissions(bool hasGroup, bool hasLifecycle, int groups, int lifecycles)
    {
        if (!hasGroup) _projects.Setup(p => p.FirstProjectGroupIdAsync(SpaceId, It.IsAny<CancellationToken>())).ReturnsAsync((int?)null);
        if (!hasLifecycle) _projects.Setup(p => p.FirstLifecycleIdAsync(SpaceId, 5, It.IsAny<CancellationToken>())).ReturnsAsync((int?)null);

        await PublishAsync(NewApp());

        _mediator.Verify(m => m.SendAsync<CreateProjectGroupCommand, CreateProjectGroupResponse>(It.Is<CreateProjectGroupCommand>(c => c.ProjectGroup.SpaceId == SpaceId), It.IsAny<CancellationToken>()), Times.Exactly(groups));
        _mediator.Verify(m => m.SendAsync<CreateLifeCycleCommand, CreateLifeCycleResponse>(It.Is<CreateLifeCycleCommand>(c => c.LifecyclePhase.Phases.Single().OptionalDeploymentTargetIds.Single() == 5), It.IsAny<CancellationToken>()), Times.Exactly(lifecycles));
    }

    private void Stored(string input, string value) => _projects.Setup(p => p.FindEnvironmentVariableValueAsync(71, PlanInputVariables.Name(input), 6, It.IsAny<CancellationToken>())).ReturnsAsync(value);

    private async Task<TException> ShouldRefuseAsync<TException>(PublishAppCommand command) where TException : Exception
    {
        var refused = await Should.ThrowAsync<TException>(() => PublishAsync(command));

        _published.ShouldBeNull("nothing is published");

        return refused;
    }
}
