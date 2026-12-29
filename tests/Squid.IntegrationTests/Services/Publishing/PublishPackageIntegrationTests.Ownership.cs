using System.Linq;
using Mediator.Net.Contracts;
using Moq;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Teams;
using Squid.Message.Attributes;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Commands.Publishing;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>Who publishes a new app owns it: through the real mediator pipeline and schema, by people whose role gives no more than publishing an app needs.</summary>
public partial class PublishPackageIntegrationTests
{
    private static readonly string[] WhatPublishingNeeds = typeof(PublishAppCommand).GetCustomAttributes<RequiresPermissionAttribute>().Select(a => a.Permission.ToString()).Append(nameof(Permission.ProjectView)).ToArray();

    [Theory]
    [InlineData("unrestricted", true)]
    [InlineData("group:apps", true)]
    [InlineData("env:prod", false)]
    public async Task WhoPublishesANewApp_OwnsIt_WhereTheyMayDeploy_AndNothingElse(string scope, bool everywhere)
    {
        var world = await SetUpAppsAsync();
        var publisher = await AddPublisherAsync(world, scope);

        var app = await PublishNewAppAsync(world, publisher);

        var role = (await RolesOnAsync(app.ProjectId)).Single();
        (role.UserId, role.TeamId, role.UserRoleName, role.AllEnvironments).ShouldBe((publisher, null, "Project Owner", everywhere));
        role.EnvironmentIds.ShouldBe(everywhere ? [] : [world.Space.EnvironmentId], "publishing opens no environment that was closed to them");

        (await MayAsync(publisher, Permission.ProjectDelete, app.ProjectId)).ShouldBeTrue();
        (await MayAsync(publisher, Permission.ProjectDelete, world.OtherProjectId)).ShouldBeFalse();
        (await MayAsync(publisher, Permission.DeploymentCreate, app.ProjectId, world.OtherEnvironmentId)).ShouldBe(everywhere);
        (await HistoryAsync(app.ProjectId)).ShouldContain(line => line.Contains("Access of user Publisher") && line.Contains("Project Owner"));
    }

    [Fact]
    public async Task ThePublisher_LetsSomebodyElseIn()
    {
        var world = await SetUpAppsAsync();
        var publisher = await AddPublisherAsync(world, "unrestricted");
        var colleague = await AddAccountAsync();
        var app = await PublishNewAppAsync(world, publisher);
        var viewer = await QueryAsync(r => r.QueryNoTracking<UserRole>(role => role.Name == BuiltInRoles.ProjectViewer.Name).Select(role => role.Id).SingleAsync());

        await SendAsAsync<AddProjectRolesCommand, AddProjectRolesResponse>(publisher, new AddProjectRolesCommand { SpaceId = world.Space.SpaceId, ProjectId = app.ProjectId, UserIds = [colleague], UserRoleId = viewer, AllEnvironments = true });

        (await MayAsync(colleague, Permission.ProjectView, app.ProjectId)).ShouldBeTrue();
    }

    [Fact]
    public async Task WhatIsNoNewApp_MakesNobodyItsOwner()
    {
        var world = await SetUpAppsAsync();
        var publisher = await AddPublisherAsync(world, "unrestricted");
        var app = await PublishNewAppAsync(world, publisher);
        var owned = await RolesOnAsync(app.ProjectId);

        var other = await AddPublisherAsync(world, "unrestricted");
        await SendAsAsync<PublishAppCommand, PublishAppResponse>(other, new PublishAppCommand { SpaceId = world.Space.SpaceId, ProjectId = app.ProjectId, PackageId = PackageId, Version = "1.0.1" });
        (await RolesOnAsync(app.ProjectId)).Select(role => role.Id).ShouldBe(owned.Select(role => role.Id), "a new version is no new app");

        await SendAsAsync<CreateProjectCommand, CreateProjectResponse>(other, new CreateProjectCommand { Project = new CreateOrUpdateProjectModel { Name = "By hand", SpaceId = world.Space.SpaceId, ProjectGroupId = world.AppsGroupId, LifecycleId = await QueryAsync(r => r.QueryNoTracking<Lifecycle>(l => l.SpaceId == world.Space.SpaceId).Select(l => l.Id).FirstAsync()), Json = "{}" } });
        (await PersonalRolesAsync()).ShouldBe(1, "only the app's publisher holds a role in person");
    }

    // Such a role could already do each step of it by itself: change the steps, make the release, deploy it.
    [Fact]
    public async Task WhoMayNotMakeProjects_PublishesANewVersion_AsTheyCouldInSteps_AndNoNewApp()
    {
        var world = await SetUpAppsAsync();
        var app = await PublishNewAppAsync(world, await AddPublisherAsync(world, "unrestricted"));
        var editor = await AddPublisherAsync(world, "unrestricted", without: Permission.ProjectCreate);
        var project = await QueryAsync(r => r.QueryNoTracking<Project>(p => p.Id == app.ProjectId).SingleAsync());
        var channelId = await QueryAsync(r => r.QueryNoTracking<Channel>(c => c.ProjectId == app.ProjectId).Select(c => c.Id).SingleAsync());

        var newVersion = await SendAsAsync<PublishAppCommand, PublishAppResponse>(editor, new PublishAppCommand { SpaceId = world.Space.SpaceId, ProjectId = app.ProjectId, PackageId = PackageId, Version = "1.0.1" });
        newVersion.Data.ProjectId.ShouldBe(app.ProjectId);

        await SendAsAsync<CreateDeploymentStepCommand, CreateDeploymentStepResponse>(editor, new CreateDeploymentStepCommand { SpaceId = world.Space.SpaceId, ProcessId = project.DeploymentProcessId, Step = new CreateOrUpdateDeploymentStepModel { Name = "By hand", StepType = "Action", Actions = [new CreateOrUpdateDeploymentActionModel { Name = "By hand", ActionType = "Squid.Script", Properties = [new ActionPropertyModel { PropertyName = "Squid.Action.Script.ScriptBody", PropertyValue = "echo hello" }] }] } });
        var release = await SendAsAsync<CreateReleaseCommand, CreateReleaseResponse>(editor, new CreateReleaseCommand { SpaceId = world.Space.SpaceId, ProjectId = app.ProjectId, ChannelId = channelId, Version = "1.0.2" });
        await SendAsAsync<CreateDeploymentCommand, CreateDeploymentResponse>(editor, new CreateDeploymentCommand { SpaceId = world.Space.SpaceId, ReleaseId = release.Data.Id, EnvironmentId = world.Space.EnvironmentId });

        foreach (var projectId in new int?[] { null, 0 })
            (await Should.ThrowAsync<PermissionDeniedException>(() => SendAsAsync<PublishAppCommand, PublishAppResponse>(editor, new PublishAppCommand { SpaceId = world.Space.SpaceId, ProjectId = projectId, PackageId = PackageId, Version = "1.0.1" }))).Permission.ShouldBe(Permission.ProjectCreate);
    }

    [Fact]
    public async Task ANewVersionOfAnAppDeletedMeanwhile_IsRefused_AndMakesNoProject()
    {
        var world = await SetUpAppsAsync();
        var app = await PublishNewAppAsync(world, await AddPublisherAsync(world, "unrestricted"));
        var editor = await AddPublisherAsync(world, "unrestricted", without: Permission.ProjectCreate);
        var asItWas = new Mock<IAppPlacementDataProvider>();
        asItWas.Setup(d => d.FindAppAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(await QueryAsync(r => r.QueryNoTracking<Project>(p => p.Id == app.ProjectId).SingleAsync()));
        asItWas.Setup(d => d.FindLastDeploymentAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(await QueryAsync(r => r.QueryNoTracking<Deployment>(d => d.ProjectId == app.ProjectId).SingleAsync()));
        asItWas.Setup(d => d.FindMachineAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(await QueryAsync(async r => await r.QueryNoTracking<Machine>().FirstAsync(m => m.Name != null)));
        asItWas.Setup(d => d.GetRolesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([Role]);
        await Run<IRepository>(repository => repository.ExecuteDeleteAsync<Project>(p => p.Id == app.ProjectId));
        var projects = await CountAsync<Project>();

        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => SendAsAsync<PublishAppCommand, PublishAppResponse>(editor, new PublishAppCommand { SpaceId = world.Space.SpaceId, ProjectId = app.ProjectId, PackageId = PackageId, Version = "1.0.1" }, builder => builder.RegisterInstance(asItWas.Object).As<IAppPlacementDataProvider>()));

        (await CountAsync<Project>()).ShouldBe(projects);
    }

    [Fact]
    public async Task APackagePublishedAsAnOrdinaryProject_MakesNobodyItsOwner()
    {
        var world = await SetUpAppsAsync();
        var publisher = await AddPublisherAsync(world, "unrestricted");

        await SendAsAsync<PublishPackageCommand, PublishPackageResponse>(publisher, new PublishPackageCommand { SpaceId = world.Space.SpaceId, PackageId = PackageId, Version = "1.0.0", EnvironmentId = world.Space.EnvironmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = "8080" } });

        (await PersonalRolesAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task AServiceAccount_PublishesAsBefore_AndOwnsNothing()
    {
        var world = await SetUpAppsAsync();

        (await PublishNewAppAsync(world, await AddPublisherAsync(world, "unrestricted", isService: true))).TaskId.ShouldBeGreaterThan(0);

        (await PersonalRolesAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task AnAppThatCouldNotBePublished_LeavesNoOwnerBehind()
    {
        var world = await SetUpAppsAsync();
        var publisher = await AddPublisherAsync(world, "unrestricted");
        var projects = await CountAsync<Project>();
        var refusing = new Mock<IDeploymentService>();
        refusing.Setup(d => d.PreviewDeploymentAsync(It.IsAny<DeploymentRequestPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentPreviewResult { CanDeploy = false });

        await Should.ThrowAsync<DeploymentValidationException>(() => PublishNewAppAsync(world, publisher, builder => builder.RegisterInstance(refusing.Object).As<IDeploymentService>()));

        refusing.Verify(d => d.PreviewDeploymentAsync(It.IsAny<DeploymentRequestPayload>(), It.IsAny<CancellationToken>()), Times.Once, "it failed after the project was made");
        (await PersonalRolesAsync()).ShouldBe(0);
        (await CountAsync<Project>()).ShouldBe(projects);
    }

    [Fact]
    public async Task AnAppWhoseOwnerCouldNotBeWritten_IsNotThereEither()
    {
        var world = await SetUpAppsAsync();
        var publisher = await AddPublisherAsync(world, "unrestricted");
        var projects = await CountAsync<Project>();
        var failing = new Mock<IPublisherOwnership>();
        failing.Setup(o => o.GiveAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        await Should.ThrowAsync<TimeoutException>(() => PublishNewAppAsync(world, publisher, builder => builder.RegisterInstance(failing.Object).As<IPublisherOwnership>()));

        (await CountAsync<Project>()).ShouldBe(projects, "both or neither, so that trying again meets a free name");
    }

    // ── Variables of a new app: whoever becomes its owner may give them ──

    // The two answers of one rule: whoever may give the variables owns the app afterwards, where it was published to.
    [Theory]
    [InlineData("unrestricted", false, true)]
    [InlineData("group:apps", false, true)]
    [InlineData("env:prod", false, true)]
    [InlineData("unrestricted", true, false)]
    public async Task ANewApp_TakesVariables_FromWhoeverWillOwnIt(string scope, bool isService, bool allowed)
    {
        var world = await SetUpAppsAsync();
        await PushAsync(world.Space.SpaceId, DockerfileApp(), "2.0.0");
        var publisher = await AddPublisherAsync(world, scope, isService);
        var projects = await CountAsync<Project>();

        if (!allowed)
        {
            (await Should.ThrowAsync<PermissionDeniedException>(() => PublishWithSecretAsync(world, publisher))).Permission.ShouldBe(Permission.VariableEdit);
            (await CountAsync<Project>()).ShouldBe(projects);
            return;
        }

        var app = await PublishWithSecretAsync(world, publisher);

        (await StoredVariablesAsync()).Single().Value.ShouldNotContain("hunter2");
        (await MayAsync(publisher, Permission.VariableEdit, app.ProjectId, world.Space.EnvironmentId)).ShouldBeTrue();

        // As its owner they may change them with the next version too.
        await PushAsync(world.Space.SpaceId, DockerfileApp("next"), "2.0.1");
        await PublishWithSecretAsync(world, publisher, "2.0.1", app.ProjectId);
    }

    [Theory]
    [InlineData("env:prod", true)]
    [InlineData("env:other", false)]
    [InlineData("group:other", false)]
    [InlineData("project:other", false)]
    public async Task WhoWillOwnANewProject_IsWhoIsMadeItsOwner(string scope, bool owns)
    {
        var world = await SetUpAppsAsync();
        var publisher = await AddPublisherAsync(world, scope);
        var app = await PublishNewAppAsync(world, await AddPublisherAsync(world, "unrestricted"));
        void As(ContainerBuilder builder) => builder.RegisterInstance<ICurrentUser>(new Publisher(publisher)).SingleInstance();

        await Run<IPublisherOwnership>(async ownership => (await ownership.WillOwnAsync(world.Space.SpaceId, world.AppsGroupId, world.Space.EnvironmentId, CancellationToken.None)).ShouldBe(owns), As);
        await Run<IPublisherOwnership>(ownership => ownership.GiveAsync(app.ProjectId, CancellationToken.None), As);

        (await MayAsync(publisher, Permission.VariableEdit, app.ProjectId, world.Space.EnvironmentId)).ShouldBe(owns);
    }

    [Fact]
    public async Task AnAppTheyDoNotOwn_TakesNoVariablesFromThem()
    {
        var world = await SetUpAppsAsync();
        await PushAsync(world.Space.SpaceId, DockerfileApp(), "2.0.0");
        await PushAsync(world.Space.SpaceId, DockerfileApp("next"), "2.0.1");
        var app = await PublishWithSecretAsync(world, await AddPublisherAsync(world, "unrestricted"));
        var before = (await StoredVariablesAsync()).Single().Value;

        await Should.ThrowAsync<PermissionDeniedException>(async () => await PublishWithSecretAsync(world, await AddPublisherAsync(world, "unrestricted"), "2.0.1", app.ProjectId));

        (await StoredVariablesAsync()).Single().Value.ShouldBe(before);
    }

    // It makes nobody an owner, so a new project is no exception for it; its preview answers as it does.
    [Fact]
    public async Task APackagePublishedAsAnOrdinaryProject_StillNeedsTheRightToChangeVariables()
    {
        var world = await SetUpAppsAsync();
        await PushAsync(world.Space.SpaceId, DockerfileApp(), "2.0.0");
        var publisher = await AddPublisherAsync(world, "unrestricted");
        var command = WithVariables(world.Space, "2.0.0", Give("DATABASE_URL", Secret));

        (await Should.ThrowAsync<PermissionDeniedException>(() => SendAsAsync<PublishPackageCommand, PublishPackageResponse>(publisher, command))).Permission.ShouldBe(Permission.VariableEdit);
        await Run<IPublishService>(async publishing => (await Should.ThrowAsync<PermissionDeniedException>(() => publishing.PreviewAsync(command, CancellationToken.None))).Permission.ShouldBe(Permission.VariableEdit), builder => builder.RegisterInstance<ICurrentUser>(new Publisher(publisher)).SingleInstance());
    }

    private async Task<PublishAppResponseData> PublishWithSecretAsync(ScopeWorld world, int publisher, string version = "2.0.0", int? projectId = null)
    {
        var command = new PublishAppCommand { SpaceId = world.Space.SpaceId, ProjectId = projectId, Name = "Shop", MachineId = await ServerIdAsync(world.Space), PackageId = PackageId, Version = version, Variables = [Give("DATABASE_URL", Secret)] };

        return (await SendAsAsync<PublishAppCommand, PublishAppResponse>(publisher, command)).Data;
    }

    private async Task<ScopeWorld> SetUpAppsAsync()
    {
        var world = await SetUpScopedAsync();

        await Run<ILifetimeScope>(scope => new BuiltInRoleSeeder().SeedAsync(scope));
        await PushAsync(world.Space.SpaceId, StaticSite("one"), "1.0.0");
        await PushAsync(world.Space.SpaceId, StaticSite("two"), "1.0.1");

        return world;
    }

    private async Task<PublishAppResponseData> PublishNewAppAsync(ScopeWorld world, int publisher, Action<ContainerBuilder> also = null)
    {
        var command = new PublishAppCommand { SpaceId = world.Space.SpaceId, Name = "Shop", MachineId = await ServerIdAsync(world.Space), PackageId = PackageId, Version = "1.0.0" };

        return (await SendAsAsync<PublishAppCommand, PublishAppResponse>(publisher, command, also)).Data;
    }

    private async Task<TResponse> SendAsAsync<TCommand, TResponse>(int userId, TCommand command, Action<ContainerBuilder> also = null) where TCommand : ICommand where TResponse : IResponse
    {
        var response = default(TResponse);

        await Run<IMediator>(async mediator => response = await mediator.SendAsync<TCommand, TResponse>(command), builder =>
        {
            builder.RegisterInstance<ICurrentUser>(new Publisher(userId)).SingleInstance();
            also?.Invoke(builder);
        });

        return response;
    }

    private async Task<TResponse> RequestAsAsync<TRequest, TResponse>(int userId, TRequest request, Action<ContainerBuilder> also = null) where TRequest : IRequest where TResponse : IResponse
    {
        var response = default(TResponse);

        await Run<IMediator>(async mediator => response = await mediator.RequestAsync<TRequest, TResponse>(request), builder =>
        {
            builder.RegisterInstance<ICurrentUser>(new Publisher(userId)).SingleInstance();
            also?.Invoke(builder);
        });

        return response;
    }

    private async Task<int> AddPublisherAsync(ScopeWorld world, string scope, bool isService = false, Permission? without = null)
    {
        var userId = await AddAccountAsync(isService);

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var team = new Team { Name = $"publishers-{userId}", SpaceId = world.Space.SpaceId };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });

            var role = new UserRole { Name = $"publishers-{userId}", IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, WhatPublishingNeeds.Where(p => p != without?.ToString()).ToList());

            var held = new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = world.Space.SpaceId };
            await scopedRoles.AddAsync(held);
            await ApplyScopeAsync(scopedRoles, held.Id, scope, world, 0);
        });

        return userId;
    }

    private async Task<int> AddAccountAsync(bool isService = false)
    {
        var account = new UserAccount { UserName = $"publisher-{Guid.NewGuid():N}", DisplayName = "Publisher", PasswordHash = "-", IsService = isService };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            account.NormalizedUserName = account.UserName.ToUpperInvariant();
            await repository.InsertAsync(account);
            await unitOfWork.SaveChangesAsync();
        });

        return account.Id;
    }

    private Task<int> PersonalRolesAsync() => QueryAsync(r => r.QueryNoTracking<ScopedUserRole>(role => role.UserId != null).CountAsync());

    private async Task<List<ProjectRoleDto>> RolesOnAsync(int projectId) => (await Run<IProjectRoleService, PagedResult<ProjectRoleDto>>(roles => roles.ListAsync(projectId, new Squid.Message.Requests.Deployments.Project.ListProjectRolesRequest { Take = 50 }, CancellationToken.None))).Items;

    private Task<List<string>> HistoryAsync(int projectId) => QueryAsync(r => r.QueryNoTracking<Squid.Core.Persistence.Entities.Events.Event>(e => e.ProjectId == projectId).Select(e => e.ReferencesJson).ToListAsync());

    private Task<bool> MayAsync(int userId, Permission permission, int projectId, int? environmentId = null) => Run<IAuthorizationService, bool>(async authorization =>
    {
        var project = await QueryAsync(r => r.QueryNoTracking<Project>(p => p.Id == projectId).SingleAsync());
        var grants = await authorization.GetScopeGrantsAsync(new ResourceScopeRequest { UserId = userId, SpaceId = project.SpaceId, Permission = permission });

        return grants.Any(grant => ResourceScopeRules.Allows(grant, new ResourceScopeTarget(projectId, project.ProjectGroupId, environmentId), ProjectAccessLevels.AllFollowSpace));
    });
}
