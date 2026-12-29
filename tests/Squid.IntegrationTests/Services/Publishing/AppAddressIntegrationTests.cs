using System.Linq;
using Autofac;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Https;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Machines;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>The https names of apps on the real schema: nobody gets the name of another, and a name goes with its app, its environment and its server.</summary>
public class AppAddressIntegrationTests : IntegrationTestBase<AppAddressIntegrationTests>
{
    private const string Domain = "apps.example.com";

    public AppAddressIntegrationTests() : base("AppAddress", "squid_it_app_address")
    {
    }

    private async Task<T> MakeAsync<T>(Func<IRepository, IUnitOfWork, Task<T>> make)
    {
        T made = default;
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => made = await make(repository, unitOfWork));

        return made;
    }

    private Task<Machine> ServerAsync(string state = ServerHttpsStates.On) => MakeAsync(async (repository, unitOfWork) =>
    {
        var machine = await new TestDataBuilder(repository, unitOfWork).CreateMachineAsync(1, $"web-{Guid.NewGuid():N}");
        await repository.InsertAsync(new ServerHttps { SpaceId = 1, MachineId = machine.Id, BaseDomain = Domain, State = state, Attempt = 1, ChangedBy = 1, ChangedDate = DateTimeOffset.UtcNow });
        await unitOfWork.SaveChangesAsync();

        return machine;
    });

    private Task<Project> AppAsync(string name) => MakeAsync(async (repository, unitOfWork) =>
    {
        var project = await new TestDataBuilder(repository, unitOfWork).CreateProjectAsync(1, 1, 1, 1, $"{name} {Guid.NewGuid():N}");
        project.Name = name;
        project.Json = new PublishedProjectMarker($"acme.{name}", "dockerfile", "h").ToJson();
        await unitOfWork.SaveChangesAsync();

        return project;
    });

    private Task<Environment> EnvironmentAsync(string name) => MakeAsync((repository, unitOfWork) => new TestDataBuilder(repository, unitOfWork).CreateEnvironmentAsync(name));

    private sealed class ReadyServer : IHttpsProxyOnServer
    {
        public Task<HttpsProxyAnswer> TurnOnAsync(Machine machine, string baseDomain, CancellationToken ct) => throw new NotSupportedException();

        public Task<HttpsProxyAnswer> TurnOffAsync(Machine machine, CancellationToken ct) => throw new NotSupportedException();

        public Task<HttpsAppsAnswer> ApplyAppsAsync(Machine machine, HttpsApps apps, CancellationToken ct) => Task.FromResult(new HttpsAppsAnswer(new HttpsProxyAnswer(ServerHttpsStates.On), apps.Apps.ToDictionary(a => a.Host, _ => new HttpsAppState(AppHttpsStates.Ready))));
    }

    private Task DeployedAsync(Project app, Environment environment, params Machine[] servers) => Run<IAppAddresses>(a => a.DeployedAsync(new DeployedApp(app, environment, servers, 0), true, CancellationToken.None), b => b.RegisterType<ReadyServer>().As<IHttpsProxyOnServer>());

    private Task<AppAddress> FindAsync(Project app, Environment environment) => Run<IAppAddressStore, AppAddress>(s => s.FindAsync(app.Id, environment.Id, CancellationToken.None));

    private async Task<List<string>> NamesOnAsync(Machine server) => (await Run<IAppAddressStore, List<AppAddress>>(s => s.FindOnServerAsync(server.Id, CancellationToken.None))).Select(a => $"{a.Container} {a.Host}").ToList();

    [Fact]
    public async Task ANameIsGivenOnce_AndStays_AndTheNextOneGetsAnother()
    {
        var server = await ServerAsync();
        var (production, test) = (await EnvironmentAsync("Production"), await EnvironmentAsync("Test"));
        var shop = await AppAsync("shop");
        var other = await AppAsync("Shop");

        await DeployedAsync(shop, production, server);
        await DeployedAsync(shop, test, server);
        await DeployedAsync(other, test, server);
        await DeployedAsync(shop, production, server);

        (await FindAsync(shop, production)).ShouldSatisfyAllConditions(a => a.Host.ShouldBe($"shop.{Domain}"), a => a.State.ShouldBe(AppHttpsStates.Ready));
        (await FindAsync(shop, test)).Host.ShouldBe($"shop-test.{Domain}");
        (await FindAsync(other, test)).Host.ShouldBe($"app-p{other.Id}-e{test.Id}.{Domain}");
        (await NamesOnAsync(server)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task OfManyAppsAtOnce_EachGetsANameOfItsOwn()
    {
        var server = await ServerAsync();
        var environment = await EnvironmentAsync("Production");
        var apps = new List<Project>();
        for (var i = 0; i < 5; i++) apps.Add(await AppAsync("shop"));

        await Task.WhenAll(apps.Select(a => DeployedAsync(a, environment, server)));

        var names = new List<string>();
        foreach (var app in apps) names.Add((await FindAsync(app, environment)).Host);
        names.ShouldBeUnique();
        names.ShouldContain($"shop.{Domain}");
    }

    [Fact]
    public async Task AnAppThatMoves_TakesItsNameAlong_AndLeavesNothingBehind()
    {
        var (from, to) = (await ServerAsync(), await ServerAsync());
        var environment = await EnvironmentAsync("Production");
        var app = await AppAsync("shop");
        await DeployedAsync(app, environment, from);

        await DeployedAsync(app, environment, to);

        (await NamesOnAsync(from)).ShouldBeEmpty();
        (await NamesOnAsync(to)).ShouldBe([$"squid-acme-shop-p{app.Id}-e{environment.Id} shop.{Domain}"]);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("environment")]
    [InlineData("machine")]
    public async Task ANameGoes_WithItsApp_ItsEnvironment_AndItsServer(string deleted)
    {
        var server = await ServerAsync();
        var environment = await EnvironmentAsync("Production");
        var (app, other) = (await AppAsync("shop"), await AppAsync("blog"));
        var elsewhere = (Server: await ServerAsync(), Environment: await EnvironmentAsync("Other"));
        await DeployedAsync(app, environment, server);
        await DeployedAsync(other, elsewhere.Environment, elsewhere.Server);

        await Run<IRepository>(async r => _ = deleted switch
        {
            "project" => await r.ExecuteDeleteAsync<Project>(p => p.Id == app.Id),
            "environment" => await r.ExecuteDeleteAsync<Environment>(e => e.Id == environment.Id),
            _ => await r.ExecuteDeleteAsync<Machine>(m => m.Id == server.Id)
        });

        (await FindAsync(app, environment)).ShouldBeNull();
        (await FindAsync(other, elsewhere.Environment)).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(Domain, 1)]
    [InlineData("other.example.com", 0)]
    [InlineData("s.example.com", 0)]        // the end of the domain is not the domain
    [InlineData(null, 0)]                   // https is off
    public async Task WhenTheServersDomainChanges_OnlyNamesUnderItStay(string domain, int left)
    {
        var (server, another) = (await ServerAsync(), await ServerAsync());
        var environment = await EnvironmentAsync("Production");
        var (app, blog) = (await AppAsync("shop"), await AppAsync("blog"));
        await DeployedAsync(app, environment, server);
        await DeployedAsync(blog, environment, another);

        await Run<IAppAddresses>(a => a.ServerChangedAsync(server, domain, CancellationToken.None), b => b.RegisterType<ReadyServer>().As<IHttpsProxyOnServer>());

        (await NamesOnAsync(server)).Count.ShouldBe(left);
        (await NamesOnAsync(another)).Count.ShouldBe(1);
    }

    // ── What is still to be told ──

    private Task<T> ScheduleAsync<T>(Func<IAppAddressSchedule, Task<T>> ask) => Run<IAppAddressSchedule, T>(ask);

    private Task<bool> IsDueAsync(Machine server) => ScheduleAsync(async s => (await s.FindDueAsync(1000, CancellationToken.None)).Contains(server.Id));

    private Task SetDueAsync(Machine server, TimeSpan fromNow) => Run<IRepository>(r => r.ExecuteUpdateAsync<ServerHttps>(h => h.MachineId == server.Id, s => s.SetProperty(h => h.AppsDueDate, DateTimeOffset.UtcNow + fromNow)));

    private Task<TimeSpan> DueInAsync(Machine server) => Run<IServerHttpsStore, TimeSpan>(async s => (await s.FindAsync(server.Id, CancellationToken.None)).AppsDueDate.GetValueOrDefault() - DateTimeOffset.UtcNow);

    [Fact]
    public async Task ADueServer_IsTakenOnce_AndComesBackWhenNobodyEndsIt()
    {
        var server = await ServerAsync();
        (await IsDueAsync(server)).ShouldBeTrue("nothing was told yet");

        var taken = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ScheduleAsync(s => s.TakeAsync(server.Id, true, CancellationToken.None))));

        taken.Count(t => t != null).ShouldBe(1);
        (await IsDueAsync(server)).ShouldBeFalse();
        (await DueInAsync(server)).ShouldBeInRange(TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5));
    }

    [Theory]
    [InlineData(true, 1, 3)]
    [InlineData(false, 55, 61)]
    public async Task AfterAnEnd_ItIsDueAgain_SoonOrInAnHour(bool again, int from, int to)
    {
        var server = await ServerAsync();
        var revision = await ScheduleAsync(s => s.TakeAsync(server.Id, true, CancellationToken.None));

        await Run<IAppAddressSchedule>(s => s.EndAsync(server.Id, revision!.Value, again, CancellationToken.None));

        (await DueInAsync(server)).ShouldBeInRange(TimeSpan.FromMinutes(from), TimeSpan.FromMinutes(to));
    }

    [Fact]
    public async Task AChangeWhileAServerIsTold_IsNotForgotten()
    {
        var server = await ServerAsync();
        var revision = await ScheduleAsync(s => s.TakeAsync(server.Id, true, CancellationToken.None));

        await Run<IAppAddressSchedule>(s => s.ExpectChangeAsync([server.Id], CancellationToken.None));
        await Run<IAppAddressSchedule>(s => s.EndAsync(server.Id, revision!.Value, false, CancellationToken.None));

        (await DueInAsync(server)).ShouldBeLessThan(TimeSpan.FromMinutes(3));
    }

    [Fact]
    public async Task EachNumberIsHigher_AlsoAfterABackupWasRestored()
    {
        var server = await ServerAsync();
        var first = await ScheduleAsync(s => s.TakeAsync(server.Id, false, CancellationToken.None));
        var second = await ScheduleAsync(s => s.TakeAsync(server.Id, false, CancellationToken.None));
        await Run<IRepository>(r => r.ExecuteUpdateAsync<ServerHttps>(h => h.MachineId == server.Id, s => s.SetProperty(h => h.AppsRevision, 0)));

        var third = await ScheduleAsync(s => s.TakeAsync(server.Id, false, CancellationToken.None));

        second!.Value.ShouldBeGreaterThan(first!.Value);
        third!.Value.ShouldBeGreaterThan(second.Value);
    }

    [Theory]
    [InlineData(ServerHttpsStates.Starting)]
    [InlineData(ServerHttpsStates.Stopping)]
    [InlineData(ServerHttpsStates.Failed)]
    public async Task AServerWhoseHttpsIsNotOn_IsNeverTold(string state)
    {
        var server = await ServerAsync(state);

        (await IsDueAsync(server)).ShouldBeFalse();
        (await ScheduleAsync(s => s.TakeAsync(server.Id, false, CancellationToken.None))).ShouldBeNull();
    }

    [Theory]
    [InlineData(TaskState.Executing, true)]
    [InlineData(TaskState.Cancelling, true)]
    [InlineData(TaskState.Paused, true)]
    [InlineData(TaskState.Cancelled, false)]
    [InlineData(TaskState.Failed, false)]
    public async Task ADeploymentThatCanStillChangeContainers_IsSeen(string state, bool expected)
    {
        var (server, another) = (await ServerAsync(), await ServerAsync());
        var environment = await EnvironmentAsync("Production");
        var (app, blog) = (await AppAsync("shop"), await AppAsync("blog"));
        await DeployedAsync(app, environment, server);
        await DeployedAsync(blog, environment, another);
        var task = await MakeAsync(async (repository, unitOfWork) =>
        {
            var made = await new TestDataBuilder(repository, unitOfWork).CreateServerTaskAsync(state);
            (made.ProjectId, made.EnvironmentId) = (app.Id, environment.Id);
            await unitOfWork.SaveChangesAsync();

            return made;
        });

        (await ScheduleAsync(s => s.IsDeployingAsync(server.Id, null, CancellationToken.None))).ShouldBe(expected);
        (await ScheduleAsync(s => s.IsDeployingAsync(server.Id, task.Id, CancellationToken.None))).ShouldBeFalse();
        (await ScheduleAsync(s => s.IsDeployingAsync(another.Id, null, CancellationToken.None))).ShouldBeFalse();
    }

    [Fact]
    public async Task ADeploymentThatWasStopped_IsFollowedByTheNextSweep()
    {
        var server = await ServerAsync();
        var environment = await EnvironmentAsync("Production");
        var app = await AppAsync("shop");

        await Run<IAppAddresses>(a => a.DeployingAsync(new DeployedApp(app, environment, [server], 0), CancellationToken.None));
        (await FindAsync(app, environment)).State.ShouldBe(AppHttpsStates.Waiting);
        (await DueInAsync(server)).ShouldBeLessThan(TimeSpan.FromMinutes(3));

        await SetDueAsync(server, TimeSpan.FromSeconds(-1));
        await Run<IRepository>(r => r.ExecuteUpdateAsync<Machine>(m => m.Id == server.Id, s => s.SetProperty(m => m.Endpoint, """{"CommunicationStyle":"TentaclePolling"}""")));
        await Run<IAppAddresses>(a => a.ApplyDueAsync(server.Id, CancellationToken.None), b => b.RegisterType<ReadyServer>().As<IHttpsProxyOnServer>());

        (await FindAsync(app, environment)).State.ShouldBe(AppHttpsStates.Ready);
        (await IsDueAsync(server)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(ServerHttpsStates.On, 1)]
    [InlineData(ServerHttpsStates.Failed, 0)]
    [InlineData(ServerHttpsStates.Stopping, 0)]
    public async Task AnAddressIsShown_OnlyWhileHttpsOfTheServerIsOn(string state, int shown)
    {
        var server = await ServerAsync();
        var environment = await EnvironmentAsync("Production");
        var app = await AppAsync("shop");
        await DeployedAsync(app, environment, server);
        await Run<IRepository>(r => r.ExecuteUpdateAsync<ServerHttps>(h => h.MachineId == server.Id, s => s.SetProperty(h => h.State, state)));

        (await Run<IAppQueryDataProvider, List<AppAddress>>(d => d.GetAddressesAsync([app.Id], CancellationToken.None))).Count.ShouldBe(shown);
    }
}
