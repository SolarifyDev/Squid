using System.Linq;
using Autofac;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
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

    private Task DeployedAsync(Project app, Environment environment, params Machine[] servers) => Run<IAppAddresses>(a => a.DeployedAsync(app, environment, servers, CancellationToken.None), b => b.RegisterType<ReadyServer>().As<IHttpsProxyOnServer>());

    private Task<AppAddress> FindAsync(Project app, Environment environment) => Run<IAppAddressStore, AppAddress>(s => s.FindAsync(app.Id, environment.Id, CancellationToken.None));

    private async Task<List<string>> NamesOnAsync(Machine server) => (await Run<IAppAddressStore, List<(AppAddress Address, string PackageId)>>(s => s.FindOnServerAsync(server.Id, CancellationToken.None))).Select(a => $"{a.PackageId} {a.Address.Host}").ToList();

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
        (await NamesOnAsync(to)).ShouldBe([$"acme.shop shop.{Domain}"]);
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
