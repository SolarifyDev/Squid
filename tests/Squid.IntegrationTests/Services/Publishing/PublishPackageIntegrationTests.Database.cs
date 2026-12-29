using Autofac;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Apps;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>The database of an app, on the real schema: its password is made once and is in the release that is deployed, and Squid touches only variables it wrote itself.</summary>
public partial class PublishPackageIntegrationTests
{
    private const string AddressVariable = AppVariableNames.Prefix + "DATABASE_URL";

    private Task<PublishPackageResponseData> PublishWithDatabaseAsync(Space space, string version, string kind)
    {
        var command = PublishCommand(space);
        (command.Version, command.RecipeKind) = (version, DockerfileRecipe.RecipeKind);

        if (kind != null) command.Inputs = new(command.Inputs) { [PlanInputNames.Database] = kind };

        return Run<IPublishService, PublishPackageResponseData>(p => p.PublishAsync(command, CancellationToken.None), APersonIsThere);
    }

    private async Task<List<Variable>> VariablesOfAsync(int projectId, string name)
    {
        var project = await ProjectAsync(projectId);

        return await QueryAsync(r => r.QueryNoTracking<Variable>(v => v.VariableSetId == project.VariableSetId && v.Name == name).ToListAsync());
    }

    private async Task<List<string>> ReleasedValuesAsync(int releaseId, string name)
    {
        var release = await QueryAsync(r => r.QueryNoTracking<Squid.Core.Persistence.Entities.Deployments.Release>(r => r.Id == releaseId).SingleAsync());
        var snapshot = await Run<IDeploymentSnapshotService, Squid.Message.Models.Deployments.Snapshots.VariableSetSnapshotDto>(s => s.LoadVariableSetSnapshotAsync(release.ProjectVariableSetSnapshotId, CancellationToken.None));

        return snapshot.Data.Variables.Where(v => v.Name == name).Select(v => v.Value).ToList();
    }

    [Fact]
    public async Task ADatabase_HasOnePasswordForEver_WhichIsInEveryRelease()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 4; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");

        var app = await PublishWithDatabaseAsync(space, "1.0.0", "postgresql");
        var made = (await VariablesOfAsync(app.ProjectId, AppDatabase.PasswordVariable)).ShouldHaveSingleItem();
        var password = (await ReleasedValuesAsync(app.ReleaseId, AppDatabase.PasswordVariable)).ShouldHaveSingleItem();

        made.IsSensitive.ShouldBeTrue();
        made.Value.ShouldNotContain(password, customMessage: "it is stored encrypted");
        password.ShouldMatch("^[A-Za-z0-9]{40}$");
        (await VariablesOfAsync(app.ProjectId, AddressVariable)).ShouldHaveSingleItem().ShouldSatisfyAllConditions(v => v.IsSensitive.ShouldBeFalse(), v => v.Value.ShouldBe("postgresql://app:#{Squid.Publish.Database.Password}@squid-database:5432/app"));

        var next = await PublishWithDatabaseAsync(space, "1.0.1", null);
        next.ProcessUpdated.ShouldBeFalse();
        (await ReleasedValuesAsync(next.ReleaseId, AppDatabase.PasswordVariable)).ShouldBe([password]);

        await PublishWithDatabaseAsync(space, "1.0.2", "");
        (await VariablesOfAsync(app.ProjectId, AddressVariable)).ShouldBeEmpty();
        (await VariablesOfAsync(app.ProjectId, AppDatabase.PasswordVariable)).Single().Id.ShouldBe(made.Id, "the data is still there, and takes no other password");

        var again = await PublishWithDatabaseAsync(space, "1.0.3", "postgresql");
        (await ReleasedValuesAsync(again.ReleaseId, AppDatabase.PasswordVariable)).ShouldBe([password]);
    }

    [Fact]
    public async Task ThePassword_IsMadeOnce_ForEachEnvironment()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp("0"), "1.0.0");
        var app = await PublishWithDatabaseAsync(space, "1.0.0", null);
        var set = (await ProjectAsync(app.ProjectId)).VariableSetId;

        Task<bool> EnsureAsync(int environmentId) => Run<IAppDatabasePassword, bool>(p => p.EnsureAsync(set, environmentId, CancellationToken.None));

        (await Task.WhenAll(EnsureAsync(1), EnsureAsync(1), EnsureAsync(1))).Count(isNew => isNew).ShouldBe(1);
        (await EnsureAsync(2)).ShouldBeTrue();
        (await VariablesOfAsync(app.ProjectId, AppDatabase.PasswordVariable)).Select(v => v.Value).Distinct().Count().ShouldBe(2);
    }

    // Refused as a whole: no password, no variable, no step.
    [Fact]
    public async Task AnAppWithAnAddressOfItsOwn_KeepsIt_AndNothingIsStored()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 2; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");
        var command = PublishCommand(space);
        (command.Version, command.RecipeKind, command.Variables) = ("1.0.0", DockerfileRecipe.RecipeKind, [new AppVariableModel { Name = "DATABASE_URL", Value = "postgresql://mine", IsSensitive = false }]);
        var app = await Run<IPublishService, PublishPackageResponseData>(p => p.PublishAsync(command, CancellationToken.None));

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PublishWithDatabaseAsync(space, "1.0.1", "postgresql"))).Input.ShouldBe("database");

        (await VariablesOfAsync(app.ProjectId, AddressVariable)).Single().Value.ShouldBe("postgresql://mine");
        (await VariablesOfAsync(app.ProjectId, AppDatabase.PasswordVariable)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AReleaseFromBeforeTheDatabase_IsDeployedNeitherByPublishingNorByHand()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 2; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");

        var before = await PublishWithDatabaseAsync(space, "1.0.0", null);
        await DeployAsync(space, before.ReleaseId);
        var now = await PublishWithDatabaseAsync(space, "1.0.1", "postgresql");
        await DeployAsync(space, now.ReleaseId);

        (await Should.ThrowAsync<ReleaseWithoutSettingsException>(() => PublishWithDatabaseAsync(space, "1.0.0", null))).Missing.ShouldBe(ReleaseSettings.Database);
        (await Should.ThrowAsync<DeploymentValidationException>(() => DeployAsync(space, before.ReleaseId))).Message.ShouldContain("version 1.0.0 does not start the app's database");
        (await PreviewAsync(space, now.ReleaseId)).CanDeploy.ShouldBeTrue();
    }

    [Fact]
    public async Task TheAppsOwnPage_SaysWhichDatabaseItHas()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp("0"), "1.0.0");
        var server = (await ServersOfAsync(space)).Single();
        var command = new PublishAppCommand { SpaceId = space.SpaceId, Name = "Shop", MachineId = server, PackageId = PackageId, Version = "1.0.0", Database = "postgresql", DatabaseVariable = "DB_URL" };

        var app = await Run<Mediator.Net.IMediator, PublishAppResponseData>(async m => (await m.SendAsync<PublishAppCommand, PublishAppResponse>(command)).Data, APersonIsThere);

        var shown = await GetAppAsync(space, app.ProjectId);
        (shown.Database, shown.DatabaseVariable).ShouldBe(("postgresql", "DB_URL"));
    }

    /// <summary>Stands in for the server; what the scripts do there has tests of its own.</summary>
    private sealed class ServerWithBackups : IDatabaseOnServer
    {
        public string Refuses { get; set; }

        public Task<DatabaseWorkResult> DeleteAsync(Machine machine, ServerVolume volume, CancellationToken ct) => Task.FromResult(new DatabaseWorkResult(Refuses));

        public List<string> Asked { get; } = [];

        public Task<DatabaseWorkResult> BackUpAsync(Machine machine, ServerVolume volume, string file, CancellationToken ct)
        {
            Asked.Add($"{volume.Volume} to {file}");

            return Task.FromResult(new DatabaseWorkResult(null, Size: 4096, Backups: [file]));
        }

        public Task<DatabaseWorkResult> RestoreAsync(Machine machine, ServerVolume volume, string from, string file, CancellationToken ct)
        {
            Asked.Add($"{volume.Volume} from {from}, saved to {file}");

            return Task.FromResult(new DatabaseWorkResult(null, Size: 4096, IsSavedBefore: true, Backups: [from, file]));
        }
    }

    [Fact]
    public async Task ABackupAndARestore_ThroughTheWholePipeline_WithWhoAskedForThem()
    {
        var world = await SetUpAppAsync();
        var machine = (await QueryAsync(r => r.QueryNoTracking<Machine>(m => m.SpaceId == world.SpaceId).FirstAsync())).Id;
        await HasDatabaseAsync(world, machine, world.ProjectId, "squid-shop-database-data");
        var server = new ServerWithBackups();

        async Task<AppDatabaseDto> ShownAsync() => (await RequestAsAsync<GetAppDatabasesRequest, GetAppDatabasesResponse>(world.Editor, new GetAppDatabasesRequest { SpaceId = world.SpaceId, ProjectId = world.ProjectId })).Data.ShouldHaveSingleItem();
        Task WorkAsync(int id) => Run<Mediator.Net.IMediator>(m => m.SendAsync<WorkOnAppDatabaseCommand, WorkOnAppDatabaseResponse>(new WorkOnAppDatabaseCommand { WorkId = id }), b => b.RegisterInstance<IDatabaseOnServer>(server));

        var database = await ShownAsync();
        database.LastGoodBackup.ShouldBeNull();

        var backup = (await SendAsAsync<BackUpAppDatabaseCommand, BackUpAppDatabaseResponse>(world.Editor, new BackUpAppDatabaseCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, DatabaseId = database.Id })).Data;
        (backup.State, string.IsNullOrEmpty(backup.AskedBy)).ShouldBe((AppDatabaseWorkStates.Working, false));
        await Should.ThrowAsync<AppDatabaseRefusedException>(() => SendAsAsync<RestoreAppDatabaseCommand, RestoreAppDatabaseResponse>(world.Editor, new RestoreAppDatabaseCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, DatabaseId = database.Id, BackupId = backup.Id }));
        await WorkAsync(backup.Id);
        await WorkAsync(backup.Id);
        (await ShownAsync()).LastGoodBackup.ShouldNotBeNull();

        var restore = (await SendAsAsync<RestoreAppDatabaseCommand, RestoreAppDatabaseResponse>(world.Editor, new RestoreAppDatabaseCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, DatabaseId = database.Id, BackupId = backup.Id })).Data;
        await WorkAsync(restore.Id);

        var shown = (await ShownAsync()).Work;
        shown.Select(w => (w.Id, w.Kind, w.State, w.CanBeRestored, w.FromId)).ShouldBe([(restore.Id, "restore", "done", true, backup.Id), (backup.Id, "backup", "done", true, null)]);
        server.Asked.Count.ShouldBe(2);
        server.Asked[1].ShouldStartWith("squid-shop-database-data from ");

        var said = (await QueryAsync(r => r.QueryNoTracking<Squid.Core.Persistence.Entities.Events.Event>(e => e.ProjectId == world.ProjectId).ToListAsync())).Where(e => e.ReferencesJson?.Contains("being restored") == true).ShouldHaveSingleItem();
        said.UserId.ShouldBe(world.Editor);
    }

    private Task HasDatabaseAsync(AppWorld world, int machineId, int projectId, string volume) => Run<IServerVolumeStore>(s => s.ExpectDatabaseAsync(new ServerVolume { SpaceId = world.SpaceId, MachineId = machineId, MachineName = "web", Volume = volume, Kind = ServerVolumeKinds.Database, ProjectId = projectId, EnvironmentId = 1, AppName = "Shop", EnvironmentName = "Test" }, CancellationToken.None));

    // The database stays when its app is deleted. Somebody whose role is for one project cannot be told whether the others were theirs.
    [Fact]
    public async Task TheDatabaseOfADeletedApp_IsListedForWhoSeesEveryProject_AndDeletedByThem()
    {
        const int gone = 987653;
        var world = await SetUpAppAsync();
        var machine = (await QueryAsync(r => r.QueryNoTracking<Machine>(m => m.SpaceId == world.SpaceId).FirstAsync())).Id;
        await HasDatabaseAsync(world, machine, world.ProjectId, "squid-shop-database-data");
        await HasDatabaseAsync(world, machine, gone, "squid-gone-database-data");
        var all = await AddAccountAsync();
        var owner = await QueryAsync(r => r.QueryNoTracking<UserRole>(role => role.Name == BuiltInRoles.SpaceOwner.Name).Select(role => role.Id).SingleAsync());
        await Run<IScopedUserRoleDataProvider>(roles => roles.AddAsync(new ScopedUserRole { UserId = all, UserRoleId = owner, SpaceId = world.SpaceId }));
        var server = new ServerWithBackups { Refuses = AppDatabaseProblems.DatabaseInUse };

        async Task<PagedResult<AppDatabaseDto>> SeenBy(int userId) => (await RequestAsAsync<GetDatabasesOfDeletedAppsRequest, GetDatabasesOfDeletedAppsResponse>(userId, new GetDatabasesOfDeletedAppsRequest { SpaceId = world.SpaceId })).Data;

        async Task DeleteAsync()
        {
            var id = (await SeenBy(all)).Items.Single().Id;
            var work = (await SendAsAsync<DeleteAppDatabaseCommand, DeleteAppDatabaseResponse>(all, new DeleteAppDatabaseCommand { SpaceId = world.SpaceId, ProjectId = gone, DatabaseId = id, AppName = "Shop" })).Data;
            await Run<Mediator.Net.IMediator>(m => m.SendAsync<WorkOnAppDatabaseCommand, WorkOnAppDatabaseResponse>(new WorkOnAppDatabaseCommand { WorkId = work.Id }), b => b.RegisterInstance<IDatabaseOnServer>(server));
        }

        (await SeenBy(all)).Items.Select(d => (d.ProjectId, d.AppName, d.Volume)).ShouldBe([(gone, "Shop", "squid-gone-database-data")]);
        (await SeenBy(world.Editor)).TotalCount.ShouldBe(0);

        await DeleteAsync();
        (await SeenBy(all)).Items.Single().Work.Single().ShouldSatisfyAllConditions(w => (w.Kind, w.State, w.Code).ShouldBe(("delete", "failed", AppDatabaseProblems.DatabaseInUse)));

        server.Refuses = null;
        await DeleteAsync();
        (await SeenBy(all)).TotalCount.ShouldBe(0);
        (await QueryAsync(r => r.QueryNoTracking<Squid.Core.Persistence.Entities.Events.Event>(e => e.ProjectId == gone).ToListAsync())).Count.ShouldBe(4, "each time that it was asked, and how it ended");
        (await RequestAsAsync<GetAppDatabasesRequest, GetAppDatabasesResponse>(world.Editor, new GetAppDatabasesRequest { SpaceId = world.SpaceId, ProjectId = world.ProjectId })).Data.Count.ShouldBe(1, "that of the other app");
    }
}
