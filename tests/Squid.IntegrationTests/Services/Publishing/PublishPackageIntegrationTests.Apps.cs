using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Mediator.Net;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Commands.Apps;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Apps;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>Publishing by server only (<see cref="IAppPublishService"/>), through the same real services and schema.</summary>
public partial class PublishPackageIntegrationTests
{
    private Task<int> ServerIdAsync(Space space, string name = "web-1") => QueryAsync(r => r.QueryNoTracking<Machine>(m => m.SpaceId == space.SpaceId && m.Name == name).Select(m => m.Id).SingleAsync());

    private async Task<PublishAppResponseData> PublishAppAsync(PublishAppCommand command)
    {
        PublishAppResponseData data = null;

        await Run<IMediator>(async mediator => data = (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(command)).Data);

        return data;
    }

    [Fact]
    public async Task AnApp_GoesToTheChosenServerOnly_AndItsNextVersionToTheSameOne()
    {
        var space = await SetUpAsync();

        await AddSecondServerAsync(space);
        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");
        await PushAsync(space.SpaceId, StaticSite("two"), "1.0.1");

        var serverId = await ServerIdAsync(space, "web-2");
        var first = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "My shop", MachineId = serverId, PackageId = PackageId, Version = "1.0.0", HealthPath = "/up" });
        var second = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, ProjectId = first.ProjectId, PackageId = PackageId, Version = "1.0.1" });

        first.EnvironmentId.ShouldBe(space.EnvironmentId);
        second.ProjectId.ShouldBe(first.ProjectId);
        (await ProjectAsync(first.ProjectId)).Name.ShouldBe("My shop");

        foreach (var deploymentId in new[] { first.DeploymentId, second.DeploymentId })
        {
            var deployment = await QueryAsync(r => r.QueryNoTracking<Deployment>(d => d.Id == deploymentId).SingleAsync());

            DeploymentTargetFinder.ParseTargetSelection(deployment.Json).SpecificMachineIds.ShouldBe([serverId], "web-1 has the same role and must be left alone");
        }

        (await InputVariablesAsync(first.ProjectId)).OrderBy(v => v.Name).Select(v => (v.Name, v.Value)).ShouldBe([("Squid.Publish.Input.healthPath", "/up"), ("Squid.Publish.Input.hostPort", "auto")], "the second version kept the first one's settings");
    }

    [Fact]
    public async Task ASpaceWithNothingButAServer_CanPublishItsFirstApp()
    {
        var space = await SetUpAsync();

        await RemoveDefaultsAsync(space);
        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");

        var app = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "First", MachineId = await ServerIdAsync(space), PackageId = PackageId, Version = "1.0.0" });

        app.TaskId.ShouldBeGreaterThan(0);
        (await QueryAsync(r => r.QueryNoTracking<ProjectGroup>(g => g.SpaceId == space.SpaceId).CountAsync())).ShouldBe(1);
        (await QueryAsync(r => r.QueryNoTracking<Lifecycle>(l => l.SpaceId == space.SpaceId).CountAsync())).ShouldBe(1);
    }

    [Fact]
    public async Task APackageThatIsAnAppAlready_IsNotReplacedByANewAppOfTheSamePackage()
    {
        var space = await SetUpAsync();
        var serverId = await ServerIdAsync(space);

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");
        await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "Shop", MachineId = serverId, PackageId = PackageId, Version = "1.0.0" });

        await Should.ThrowAsync<AppAlreadyExistsException>(() => PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "Another", MachineId = serverId, PackageId = PackageId, Version = "1.0.0" }));

        (await CountAsync<Deployment>()).ShouldBe(1);
    }

    [Fact]
    public async Task TheAppsList_ShowsOnlyWhatPublishingMade_WithTheVersionOnlineAndWhatWentWrongSince()
    {
        var space = await SetUpAsync();
        var serverId = await ServerIdAsync(space);

        (await GetAppsAsync(space)).ShouldBeEmpty();

        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");
        await PushAsync(space.SpaceId, StaticSite("two"), "1.0.1");
        await PushAsync(space.SpaceId, StaticSite("six"), "1.0.2");
        await InsertOtherProjectAsync(space);

        var first = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "Shop", MachineId = serverId, PackageId = PackageId, Version = "1.0.0", ContainerPort = 8080 });

        (await GetAppsAsync(space)).Single().Status.ShouldBe(AppStatus.Publishing);

        await FinishAsync(first.TaskId, TaskState.Success, new PublishOutcome { MachineId = serverId, Port = 20005, Host = "10.0.0.8" });

        var second = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, ProjectId = first.ProjectId, PackageId = PackageId, Version = "1.0.1" });

        await FinishAsync(second.TaskId, TaskState.Success, new PublishOutcome { MachineId = serverId, Port = 20005, Host = "10.0.0.8" });

        var third = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, ProjectId = first.ProjectId, PackageId = PackageId, Version = "1.0.2" });

        await FinishAsync(third.TaskId, TaskState.Failed, new PublishOutcome { MachineId = serverId, FailureCode = PublishFailureCodes.ExitedAtStart, FailureDetail = "1" });

        (await GetAppsAsync(space)).Single().ShouldSatisfyAllConditions(
            a => a.Name.ShouldBe("Shop"),
            a => a.Status.ShouldBe(AppStatus.NeedsAttention),
            a => a.Version.ShouldBe("1.0.1"),
            a => a.Address.ShouldBe("http://10.0.0.8:20005"),
            a => a.Problem.Code.ShouldBe(PublishFailureCodes.ExitedAtStart),
            a => a.Servers.Single().Name.ShouldBe("web-1"));

        PagedResult<AppDto> beyond = null;

        await Run<IMediator>(async mediator => beyond = (await mediator.RequestAsync<GetAppsRequest, GetAppsResponse>(new GetAppsRequest { SpaceId = space.SpaceId, Skip = 1 })).Data);

        beyond.ShouldSatisfyAllConditions(p => p.Items.ShouldBeEmpty(), p => p.TotalCount.ShouldBe(1));

        var app = await GetAppAsync(space, first.ProjectId);

        app.LastTaskId.ShouldBe(third.TaskId);
        app.Versions.Select(v => (v.Version, v.State, v.IsOnline, v.CanGoBackTo)).ShouldBe([("1.0.2", TaskState.Failed, false, false), ("1.0.1", TaskState.Success, true, false), ("1.0.0", TaskState.Success, false, true)]);
    }

    [Fact]
    public async Task TheServersList_PutsTheUsableOnesFirst_AndLeavesOutWhatIsNoServer()
    {
        var space = await KubernetesEnvironmentAsync(await SetUpAsync());

        await AddSecondServerAsync(space, isDisabled: true, name: "a-web");

        List<AppServerDto> servers = null;

        await Run<IMediator>(async mediator => servers = (await mediator.RequestAsync<GetAppServersRequest, GetAppServersResponse>(new GetAppServersRequest { SpaceId = space.SpaceId })).Data.Items);

        servers[0].ShouldSatisfyAllConditions(s => s.Name.ShouldBe("web-1"), s => s.Available.ShouldBeTrue(), s => s.Reason.ShouldBeNull());
        servers.Single(s => s.Name == "a-web").ShouldSatisfyAllConditions(s => s.Available.ShouldBeFalse(), s => s.Reason.ShouldContain("turned off"));

        var machines = await QueryAsync(r => r.QueryNoTracking<Machine>(m => m.SpaceId == space.SpaceId).ToListAsync());
        var clusters = machines.Where(m => m.Endpoint.Contains("Kubernetes")).Select(m => m.Name).ToList();

        clusters.ShouldNotBeEmpty();
        servers.Select(s => s.Name).Intersect(clusters).ShouldBeEmpty("a cluster is no server");

        PagedResult<AppServerDto> second = null;

        await Run<IMediator>(async mediator => second = (await mediator.RequestAsync<GetAppServersRequest, GetAppServersResponse>(new GetAppServersRequest { SpaceId = space.SpaceId, Skip = 1, Take = 1 })).Data);

        second.ShouldSatisfyAllConditions(p => p.Items.Single().Id.ShouldBe(servers[1].Id), p => p.TotalCount.ShouldBe(servers.Count));
    }

    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public async Task AnApp_SaysWhereEachVersionCameFrom()
    {
        var space = await SetUpAsync();
        var amy = await InsertPersonAsync("Amy");

        await PushFromAsync(space, StaticSite("one"), "1.0.0", Commit.ToUpperInvariant());
        await PushFromAsync(space, StaticSite("two"), "1.0.1", "not a commit");
        var (third, fourth) = (StaticSite("six"), StaticSite("ten"));
        await PushFromAsync(space, third, "1.0.2", Commit);
        await PushFromAsync(space, fourth, "1.0.3", Commit);
        await ExecuteAsync($"UPDATE builtin_package SET published_by = {amy} WHERE version <> '1.0.3'");
        await ExecuteAsync("INSERT INTO user_account SELECT (u).* FROM (SELECT jsonb_populate_record(a, '{\"id\": 8888, \"user_name\": \"internal\", \"normalized_user_name\": \"INTERNAL\", \"display_name\": \"Internal\"}') AS u FROM user_account a WHERE NOT EXISTS (SELECT 1 FROM user_account WHERE id = 8888) LIMIT 1) one".Replace("{", "{{").Replace("}", "}}"));
        await ExecuteAsync("UPDATE builtin_package SET published_by = 8888 WHERE version = '1.0.3'");
        await ExecuteAsync("UPDATE builtin_package SET origin = NULL WHERE version = '1.0.2'");
        await PushFromAsync(space, StaticSite("one"), "1.0.3", Commit, "Other");

        var app = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "Shop", MachineId = await ServerIdAsync(space), PackageId = PackageId, Version = "1.0.0", ContainerPort = 8080 });

        foreach (var version in new[] { "1.0.1", "1.0.2", "1.0.3" })
            await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, ProjectId = app.ProjectId, PackageId = PackageId, Version = version });

        (await OriginsAsync(space, app.ProjectId)).ShouldBe([("1.0.3", "upload", null, Commit), ("1.0.2", null, null, null), ("1.0.1", "upload", "Amy", null), ("1.0.0", "upload", "Amy", Commit)]);

        // An older server beside this one overwrites a file without knowing the column.
        await ExecuteAsync("UPDATE builtin_package SET sha256 = 'other' WHERE version = '1.0.0'");
        // Somebody added a step with another package to the project: its version is one of this package too, so which one is meant is not known.
        await ExecuteAsync("INSERT INTO release_selected_package (release_id, feed_id, action_name, package_reference_name, version) SELECT release_id, feed_id, 'Added', 'Other', '1.0.3' FROM release_selected_package WHERE version = '1.0.1' LIMIT 1");

        (await OriginsAsync(space, app.ProjectId)).Where(o => o.Kind != null).ShouldBe([("1.0.3", "upload", null, Commit)]);

        // The file each one has now, by which it can be published again; none where it is not known which version is meant.
        (await GetAppAsync(space, app.ProjectId)).Versions.Select(v => v.PackageSha256).ShouldBe([Convert.ToHexStringLower(SHA256.HashData(fourth)), Convert.ToHexStringLower(SHA256.HashData(third)), null, "other"]);
    }

    private async Task<List<(string Version, string Kind, string By, string Commit)>> OriginsAsync(Space space, int projectId)
    {
        return (await GetAppAsync(space, projectId)).Versions.Select(v => (v.Version, v.Origin?.Kind, v.Origin?.UploadedBy, v.Origin?.Commit)).ToList();
    }

    private Task PushFromAsync(Space space, byte[] bytes, string version, string gitSha, string packageId = PackageId)
    {
        var command = new Squid.Message.Commands.BuiltInPackages.PushBuiltInPackageCommand { SpaceId = space.SpaceId, FileName = $"{packageId}.{version}.zip", Version = version, GitSha = gitSha, Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length };

        return Run<Squid.Core.Services.Packages.BuiltIn.IBuiltInPackagePushService, Squid.Message.Commands.BuiltInPackages.PushBuiltInPackageResponseData>(push => push.PushAsync(command, CancellationToken.None));
    }

    private async Task<int> InsertPersonAsync(string displayName)
    {
        var name = $"person-{Guid.NewGuid():N}";
        var account = new Squid.Core.Persistence.Entities.Account.UserAccount { UserName = name, NormalizedUserName = name.ToUpperInvariant(), DisplayName = displayName, PasswordHash = "x" };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { await repository.InsertAsync(account); await unitOfWork.SaveChangesAsync(); });

        return account.Id;
    }

    private Task ExecuteAsync(string sql) => Run<IRepository>(repository => repository.Database.ExecuteSqlRawAsync(sql));

    private async Task<List<AppDto>> GetAppsAsync(Space space)
    {
        List<AppDto> apps = null;

        await Run<IMediator>(async mediator => apps = (await mediator.RequestAsync<GetAppsRequest, GetAppsResponse>(new GetAppsRequest { SpaceId = space.SpaceId })).Data.Items);

        return apps;
    }

    private async Task<AppDetailDto> GetAppAsync(Space space, int projectId)
    {
        AppDetailDto app = null;

        await Run<IMediator>(async mediator => app = (await mediator.RequestAsync<GetAppRequest, GetAppResponse>(new GetAppRequest { SpaceId = space.SpaceId, ProjectId = projectId })).Data);

        return app;
    }

    private Task FinishAsync(int taskId, string state, PublishOutcome outcome)
    {
        return Run<IRepository>(repository => repository.ExecuteUpdateAsync<ServerTask>(t => t.Id == taskId, s => s.SetProperty(t => t.State, state).SetProperty(t => t.JSON, PublishOutcomeJson.With(null, outcome)), CancellationToken.None));
    }

    private Task InsertOtherProjectAsync(Space space)
    {
        return Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(new Project { Name = "Ordinary", Slug = "ordinary", SpaceId = space.SpaceId, Json = "{}", IncludedLibraryVariableSetIds = "[]" });
            await unitOfWork.SaveChangesAsync();
        });
    }

    private Task AddSecondServerAsync(Space space, bool isDisabled = false, string name = "web-2")
    {
        return Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(new Machine { Name = name, Slug = name, IsDisabled = isDisabled, Roles = DeploymentTargetFinder.SerializeRoles([Role]), EnvironmentIds = DeploymentTargetFinder.SerializeIds([space.EnvironmentId]), SpaceId = space.SpaceId, Endpoint = """{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-it-b","Thumbprint":"IT-THUMBPRINT-B"}""" });
            await unitOfWork.SaveChangesAsync();
        });
    }

    private Task RemoveDefaultsAsync(Space space)
    {
        return Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var phaseIds = await (from p in repository.QueryNoTracking<LifecyclePhase>() join l in repository.QueryNoTracking<Lifecycle>(l => l.SpaceId == space.SpaceId) on p.LifecycleId equals l.Id select p.Id).ToListAsync();

            await repository.ExecuteDeleteAsync<LifecyclePhaseEnvironment>(e => phaseIds.Contains(e.PhaseId));
            await repository.ExecuteDeleteAsync<LifecyclePhase>(p => phaseIds.Contains(p.Id));
            await repository.ExecuteDeleteAsync<Lifecycle>(l => l.SpaceId == space.SpaceId);
            await repository.ExecuteDeleteAsync<ProjectGroup>(g => g.SpaceId == space.SpaceId);
            await unitOfWork.SaveChangesAsync();
        });
    }
}
