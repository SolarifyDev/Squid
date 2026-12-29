using Squid.Core.Persistence.Db;
using Autofac;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Apps;
using Autofac;
using Mediator.Net;
using Moq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Apps;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>The folder an app keeps, on the real schema: remembered for each environment, in the release that is deployed, and never lost by a publish that says nothing about it.</summary>
public partial class PublishPackageIntegrationTests
{
    // Only a person gives up a folder or takes another.
    private static void APersonIsThere(Autofac.ContainerBuilder builder) => builder.RegisterInstance(Mock.Of<IPersonBehindCall>(p => p.IsThere)).As<IPersonBehindCall>();

    private Task<PublishPackageResponseData> PublishKeepingAsync(Space space, string version, string folder, int? environmentId = null)
    {
        var command = PublishCommand(space);
        (command.Version, command.RecipeKind) = (version, DockerfileRecipe.RecipeKind);

        if (environmentId != null) command.EnvironmentId = environmentId.Value;
        if (folder != null) command.Inputs = new(command.Inputs) { [PlanInputNames.KeepFolder] = folder };

        return Run<IPublishService, PublishPackageResponseData>(p => p.PublishAsync(command, CancellationToken.None), APersonIsThere);
    }

    private async Task<Dictionary<int, string>> KeptFoldersAsync(int projectId)
    {
        var project = await ProjectAsync(projectId);

        return await Run<IPublishedProjectDataProvider, Dictionary<int, string>>(p => p.FindEnvironmentVariableValuesAsync(project.VariableSetId, KeptFilesOfRelease.Variable, CancellationToken.None));
    }

    [Fact]
    public async Task TheKeptFolder_IsRemembered_UntilSomebodyGivesAnother()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 5; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");

        var app = await PublishKeepingAsync(space, "1.0.0", null);
        var environment = PublishCommand(space).EnvironmentId;
        (await KeptFoldersAsync(app.ProjectId)).ShouldBeEmpty("nobody said anything about a folder");

        (await PublishKeepingAsync(space, "1.0.1", "/data/")).ProcessUpdated.ShouldBeTrue("the script now takes the files along");
        (await KeptFoldersAsync(app.ProjectId))[environment].ShouldBe("/data");

        (await PublishKeepingAsync(space, "1.0.2", null)).ProcessUpdated.ShouldBeFalse();
        (await KeptFoldersAsync(app.ProjectId))[environment].ShouldBe("/data");

        await PublishKeepingAsync(space, "1.0.3", "/other");
        (await KeptFoldersAsync(app.ProjectId))[environment].ShouldBe("/other");

        (await PublishKeepingAsync(space, "1.0.4", "")).ProcessUpdated.ShouldBeTrue("nothing is kept anywhere, so it has its old script again");
        (await KeptFoldersAsync(app.ProjectId))[environment].ShouldBeEmpty();
    }

    [Fact]
    public async Task AVersionFromBeforeTheFolder_IsRefused_AndChangesNothing()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 2; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");

        await PublishKeepingAsync(space, "1.0.0", null);
        var app = await PublishKeepingAsync(space, "1.0.1", "/data");

        (await Should.ThrowAsync<ReleaseWithoutSettingsException>(() => PublishKeepingAsync(space, "1.0.0", null))).Missing.ShouldBe(ReleaseSettings.Files);

        (await PublishKeepingAsync(space, "1.0.1", null)).ProcessUpdated.ShouldBeFalse("its own version still goes");
        (await KeptFoldersAsync(app.ProjectId)).Values.ShouldContain("/data");
    }

    // Going back from the page, or a release somebody deploys by hand, does not come past publishing.
    [Fact]
    public async Task ADeploymentOfARelease_IsRefusedOnlyWhereItWouldLeaveKeptFilesBehind()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 4; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");

        var before = await PublishKeepingAsync(space, "1.0.0", null);
        await DeployAsync(space, before.ReleaseId);

        var keeping = await PublishKeepingAsync(space, "1.0.1", "/data");
        await DeployAsync(space, keeping.ReleaseId);

        var refused = await Should.ThrowAsync<DeploymentValidationException>(() => DeployAsync(space, before.ReleaseId));
        refused.Message.ShouldContain("version 1.0.0 does not take along the files kept in '/data', so it would start without them");
        (await PreviewAsync(space, before.ReleaseId)).CanDeploy.ShouldBeFalse();
        (await PreviewAsync(space, keeping.ReleaseId)).CanDeploy.ShouldBeTrue();

        await PublishKeepingAsync(space, "1.0.2", "");
        await DeployAsync(space, before.ReleaseId);
    }

    [Fact]
    public async Task TheAppsOwnPage_SaysWhichFolderItKeeps()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 3; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");
        var server = (await ServersOfAsync(space)).Single();

        var app = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "Shop", MachineId = server, PackageId = PackageId, Version = "1.0.0", KeepFolder = "/data" });
        (await GetAppAsync(space, app.ProjectId)).KeepFolder.ShouldBe("/data");

        await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, ProjectId = app.ProjectId, PackageId = PackageId, Version = "1.0.1" });
        (await GetAppAsync(space, app.ProjectId)).KeepFolder.ShouldBe("/data", "a new version that says nothing about it keeps it");

        await Run<IMediator>(mediator => mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = space.SpaceId, ProjectId = app.ProjectId, PackageId = PackageId, Version = "1.0.2", KeepFolder = "" }), APersonIsThere);
        (await GetAppAsync(space, app.ProjectId)).KeepFolder.ShouldBeEmpty("somebody said that it keeps none");
    }

    [Fact]
    public async Task TheFilesOfAnApp_AreListed_AndForgottenOnlyThroughThatApp()
    {
        var world = await SetUpAppAsync();
        var server = (await QueryAsync(r => r.QueryNoTracking<Machine>(m => m.SpaceId == world.SpaceId).FirstAsync())).Id;
        await Run<IServerVolumeStore>(s => s.RecordFilesAsync([new ServerVolume { SpaceId = world.SpaceId, MachineId = server, MachineName = "web", Volume = "squid-shop-files-1", Kind = ServerVolumeKinds.Files, Folder = "/data", ProjectId = world.ProjectId, EnvironmentId = 1, AppName = "Shop", EnvironmentName = "Test" }], CancellationToken.None));

        var files = (await KeptFilesAsync(world, world.ProjectId)).ShouldHaveSingleItem();
        (files.MachineId, files.Folder, files.Volume).ShouldBe((server, "/data", "squid-shop-files-1"));

        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => ForgetAsync(world, files.Id + 1));
        await ForgetAsync(world, files.Id);
        (await KeptFilesAsync(world, world.ProjectId)).ShouldBeEmpty();

        var said = (await QueryAsync(r => r.QueryNoTracking<Event>(e => e.ProjectId == world.ProjectId).ToListAsync())).Where(e => e.ReferencesJson?.Contains("said to be lost") == true).ShouldHaveSingleItem();
        said.UserId.ShouldBe(world.Editor);
    }

    /// <summary>Stands in for the server; what the script does there has tests of its own.</summary>
    private sealed class AnsweringServer(string state) : IKeptFilesOnServer
    {
        public Task<KeptFilesAnswer> LookAsync(Machine machine, ServerVolume volume, CancellationToken ct) => Task.FromResult(new KeptFilesAnswer(state, "12.3MB", ["shop"]));

        public Task<KeptFilesAnswer> DeleteAsync(Machine machine, ServerVolume volume, CancellationToken ct) => Task.FromResult(new KeptFilesAnswer(state, "", []));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeptFiles_AreDeletedThroughTheWholePipeline_AndAnsweredNoLongerUsed(bool deleted)
    {
        var world = await SetUpAppAsync();
        var id = await KeepFilesOfAsync(world, world.ProjectId, "squid-shop-files-1");
        void Server(ContainerBuilder b) => b.RegisterInstance<IKeptFilesOnServer>(new AnsweringServer(deleted ? KeptFilesAnswer.Deleted : KeptFilesAnswer.Foreign));

        var state = await RequestAsAsync<GetAppKeptFilesStateRequest, GetAppKeptFilesStateResponse>(world.Editor, new GetAppKeptFilesStateRequest { SpaceId = world.SpaceId, ProjectId = world.ProjectId, KeptFilesId = id }, b => b.RegisterInstance<IKeptFilesOnServer>(new AnsweringServer(KeptFilesAnswer.Present)));
        (state.Data.Exists, state.Data.Size, state.Data.UsedBy.Single()).ShouldBe((true, "12.3MB", "shop"));

        var thrown = await Record.ExceptionAsync(() => SendAsAsync<DeleteAppKeptFilesCommand, DeleteAppKeptFilesResponse>(world.Editor, new DeleteAppKeptFilesCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, KeptFilesId = id, AppName = "Shop" }, Server));

        if (deleted) thrown.ShouldBeNull();
        else thrown.ShouldBeOfType<KeptFilesNotDeletableException>();
        (await KeptFilesAsync(world, world.ProjectId)).Count.ShouldBe(deleted ? 0 : 1);
        (await QueryAsync(r => r.QueryNoTracking<Event>(e => e.ProjectId == world.ProjectId).Select(e => e.ReferencesJson).ToListAsync())).Count(e => e.Contains("squid-shop-files-1")).ShouldBe(2, "that it was asked, and how it ended");
    }

    // The volumes stay when an app is deleted. Somebody whose role is for one project cannot be told whether the others were theirs.
    [Fact]
    public async Task TheFilesOfADeletedApp_AreListedForWhoSeesEveryProject_AndForNobodyElse()
    {
        var world = await SetUpAppAsync();
        await KeepFilesOfAsync(world, world.ProjectId, "squid-shop-files-1");
        var gone = await KeepFilesOfAsync(world, 987654, "squid-gone-files-1");
        var all = await AddAccountAsync();
        var owner = await QueryAsync(r => r.QueryNoTracking<UserRole>(role => role.Name == BuiltInRoles.SpaceOwner.Name).Select(role => role.Id).SingleAsync());
        await Run<IScopedUserRoleDataProvider>(roles => roles.AddAsync(new ScopedUserRole { UserId = all, UserRoleId = owner, SpaceId = world.SpaceId }));

        async Task<PagedResult<AppKeptFilesDto>> SeenBy(int userId, int space) => (await RequestAsAsync<GetKeptFilesOfDeletedAppsRequest, GetKeptFilesOfDeletedAppsResponse>(userId, new GetKeptFilesOfDeletedAppsRequest { SpaceId = space })).Data;

        var seen = await SeenBy(all, world.SpaceId);
        (seen.TotalCount, seen.Items.Single().Volume, seen.Items.Single().AppName).ShouldBe((1, "squid-gone-files-1", "Shop"));
        (await SeenBy(world.Editor, world.SpaceId)).TotalCount.ShouldBe(0);

        // Its server goes too: nobody can delete the files any more, and the entry must not stay for ever.
        await Run<IRepository>(r => r.ExecuteDeleteAsync<Machine>(m => m.SpaceId == world.SpaceId, CancellationToken.None));
        (await SeenBy(all, world.SpaceId)).TotalCount.ShouldBe(1);
        await SendAsAsync<DeleteAppKeptFilesCommand, DeleteAppKeptFilesResponse>(all, new DeleteAppKeptFilesCommand { SpaceId = world.SpaceId, ProjectId = 987654, KeptFilesId = gone, AppName = "Shop", ServerIsGone = true });
        (await SeenBy(all, world.SpaceId)).TotalCount.ShouldBe(0);
        (await QueryAsync(r => r.QueryNoTracking<Event>(e => e.ProjectId == 987654).ToListAsync())).Single().UserId.ShouldBe(all);
    }

    private async Task<int> KeepFilesOfAsync(AppWorld world, int projectId, string volume)
    {
        var server = (await QueryAsync(r => r.QueryNoTracking<Machine>(m => m.SpaceId == world.SpaceId).FirstAsync())).Id;
        await Run<IServerVolumeStore>(s => s.RecordFilesAsync([new ServerVolume { SpaceId = world.SpaceId, MachineId = server, MachineName = "web", Volume = volume, Kind = ServerVolumeKinds.Files, Folder = "/data", ProjectId = projectId, EnvironmentId = 1, AppName = "Shop", EnvironmentName = "Test" }], CancellationToken.None));

        return (await QueryAsync(r => r.QueryNoTracking<ServerVolume>(v => v.Volume == volume && v.MachineId == server).SingleAsync())).Id;
    }

    private async Task<List<AppKeptFilesDto>> KeptFilesAsync(AppWorld world, int projectId) => await Run<IAppKeptFilesService, List<AppKeptFilesDto>>(s => s.GetAsync(world.SpaceId, projectId, CancellationToken.None));

    private Task ForgetAsync(AppWorld world, int id) => SendAsAsync<ForgetAppKeptFilesCommand, ForgetAppKeptFilesResponse>(world.Editor, new ForgetAppKeptFilesCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, KeptFilesId = id });
}
