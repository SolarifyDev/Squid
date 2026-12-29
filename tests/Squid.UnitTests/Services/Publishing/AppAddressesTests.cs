using System.Linq;
using System.Linq.Expressions;
using Mediator.Net;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Https;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Machines;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>Which https name an app gets, when it loses it, and what is remembered of what the server said.</summary>
public class AppAddressesTests
{
    private const string Domain = "apps.example.com";

    private readonly Mock<IServerHttpsStore> _https = new();
    private readonly Mock<IAppAddressStore> _store = new();
    private readonly Mock<IAppAddressSchedule> _schedule = new();
    private readonly Mock<IHttpsProxyOnServer> _server = new();
    private readonly Mock<IAppPlacementDataProvider> _machines = new();
    private readonly Mock<ISquidBackgroundJobClient> _jobs = new();
    private readonly Project _app = new() { Id = 7, Name = "Shop", Json = new PublishedProjectMarker("Acme.Shop", "dockerfile", "h").ToJson() };
    private readonly Environment _environment = new() { Id = 3, Name = "Production" };
    private readonly Dictionary<string, HttpsAppState> _said = new() { [$"shop.{Domain}"] = new HttpsAppState(AppHttpsStates.Ready) };
    private HttpsProxyAnswer _answer = new(ServerHttpsStates.On);
    private AppAddress _row;
    private HttpsApps _applied;

    public AppAddressesTests()
    {
        _https.Setup(h => h.FindAsync(41, It.IsAny<CancellationToken>())).ReturnsAsync(() => new ServerHttps { SpaceId = 1, MachineId = 41, BaseDomain = Domain, State = ServerHttpsStates.On });
        _store.Setup(s => s.FindAsync(7, 3, It.IsAny<CancellationToken>())).ReturnsAsync(() => _row);
        _store.Setup(s => s.FindOnServerAsync(41, It.IsAny<CancellationToken>())).ReturnsAsync(() => [.. new[] { _row, Row("blog", 8) }.Where(r => r?.MachineId == 41)]);
        _store.Setup(s => s.GiveAsync(It.IsAny<AppAddress>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync((AppAddress wanted, IReadOnlyList<string> hosts, CancellationToken _) => { wanted.Host = hosts[0]; return _row = wanted; });
        _schedule.Setup(s => s.TakeAsync(41, It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(77);
        _machines.Setup(m => m.FindMachineAsync(1, 41, It.IsAny<CancellationToken>())).ReturnsAsync(() => Good());
        _server.Setup(s => s.ApplyAppsAsync(It.Is<Machine>(m => m.Id == 41), It.IsAny<HttpsApps>(), It.IsAny<CancellationToken>())).ReturnsAsync((Machine _, HttpsApps apps, CancellationToken _) => { _applied = apps; return new HttpsAppsAnswer(_answer, _said); });
    }

    private static AppAddress Row(string name, int projectId = 7, int machineId = 41, string domain = Domain) => new() { MachineId = machineId, ProjectId = projectId, EnvironmentId = 3, Container = $"squid-{name}-p{projectId}-e3", Host = $"{name}.{domain}", State = AppHttpsStates.Ready };

    // A server apps can run on.
    private static Machine Good() => new() { Id = 41, SpaceId = 1, EnvironmentIds = "[3]", Roles = "[\"web\"]", Endpoint = """{"CommunicationStyle":"TentaclePolling"}""" };

    private AppAddresses Addresses() => new(_https.Object, _store.Object, _schedule.Object, _server.Object, _machines.Object, _jobs.Object);

    private DeployedApp App(params int[] machineIds) => new(_app, _environment, machineIds.Select(id => new Machine { Id = id }).ToList(), 900);

    private Task DeployedAsync(params int[] machineIds) => Addresses().DeployedAsync(App(machineIds), succeeded: true, CancellationToken.None);

    private void Ended(bool again) => _schedule.Verify(s => s.EndAsync(41, 77, again, It.IsAny<CancellationToken>()), Times.Once);

    private void Expected(int machineId, Times times) => _schedule.Verify(s => s.ExpectChangeAsync(new[] { machineId }, It.IsAny<CancellationToken>()), times);

    private void Dropped(Times times) => _store.Verify(s => s.DropAsync(7, 3, It.IsAny<CancellationToken>()), times);

    private void Given(Times times) => _store.Verify(s => s.GiveAsync(It.IsAny<AppAddress>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task ANewApp_GetsAName_AndTheServerIsToldOfAllItsApps()
    {
        await DeployedAsync(41);

        (_row.MachineId, _row.ProjectId, _row.EnvironmentId, _row.Host).ShouldBe((41, 7, 3, $"shop.{Domain}"));
        (_applied.Domain, _applied.Revision, _applied.WaitFor).ShouldBe((Domain, 77, $"shop.{Domain}"));
        Ended(again: false);
        _applied.Apps.ShouldBe([new HttpsApp("app-p7-e3", "squid-acme-shop-p7-e3", $"shop.{Domain}"), new HttpsApp("app-p8-e3", "squid-blog-p8-e3", $"blog.{Domain}")]);
        _store.Verify(s => s.RecordAsync(41, $"shop.{Domain}", new HttpsAppState(AppHttpsStates.Ready, null), It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.RecordAsync(41, $"blog.{Domain}", It.IsAny<HttpsAppState>(), It.IsAny<CancellationToken>()), Times.Never, "the server said nothing of it");
    }

    [Fact]
    public async Task AnAppThatHasAName_KeepsIt_WhateverItIsCalledNow()
    {
        _row = Row("old-name");

        await DeployedAsync(41);

        Given(Times.Never());
        Dropped(Times.Never());
        _applied.WaitFor.ShouldBe($"old-name.{Domain}");
    }

    [Theory]
    [InlineData("old", 41, "other.example.com", 0)]     // the server has another domain now
    [InlineData("old", 41, "notapps.example.com", 0)]
    [InlineData("old", 9, Domain, 1)]                   // it was on another server
    public async Task ANameThatIsNotRightAnyMore_GivesWayToANewOne(string name, int machineId, string domain, int dropped)
    {
        _row = Row(name, machineId: machineId, domain: domain);

        await DeployedAsync(41);

        Given(Times.Once());
        Dropped(Times.Exactly(dropped));
        Expected(machineId, Times.Exactly(dropped));
        _row.Host.ShouldBe($"shop.{Domain}");
    }

    [Theory]
    [InlineData(new[] { 41, 42 }, 1)]       // on several servers now
    [InlineData(new[] { 42 }, 1)]           // on one without https
    [InlineData(new int[0], 1)]
    public async Task WithoutOneServerThatHasHttps_ItHasNoName(int[] machineIds, int dropped)
    {
        _row = Row("shop");

        await DeployedAsync(machineIds);

        Dropped(Times.Exactly(dropped));
        Given(Times.Never());
        _server.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(ServerHttpsStates.Starting)]
    [InlineData(ServerHttpsStates.Stopping)]
    [InlineData(ServerHttpsStates.Failed)]
    public async Task WhileHttpsIsNotOn_NothingIsDone_AndTheNameStays(string state)
    {
        _row = Row("shop");
        _https.Setup(h => h.FindAsync(41, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerHttps { MachineId = 41, BaseDomain = Domain, State = state });

        await DeployedAsync(41);

        Dropped(Times.Never());
        Given(Times.Never());
        _server.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(ServerHttpsProblems.WebServerGone)]
    [InlineData(ServerHttpsProblems.WebServerStopped)]
    [InlineData(ServerHttpsProblems.PortTaken)]
    [InlineData(ServerHttpsProblems.NotOurs)]
    [InlineData(ServerHttpsProblems.NoDocker)]
    public async Task WithoutItsWebServer_EveryAppIsWithoutItsAddress_AndTheServerSaysWhy(string code)
    {
        _row = Row("shop");
        _said.Clear();
        _answer = new HttpsProxyAnswer(ServerHttpsStates.Failed, code, "80 nginx");

        await Addresses().ApplyDueAsync(41, CancellationToken.None);

        foreach (var name in new[] { "shop", "blog" }) _store.Verify(s => s.RecordAsync(41, $"{name}.{Domain}", new HttpsAppState(AppHttpsStates.Failed, code), It.IsAny<CancellationToken>()), Times.Once);
        _https.Verify(h => h.RecordLookAsync(41, 77, _answer, It.IsAny<CancellationToken>()), Times.Once);
        Ended(again: true);
    }

    [Fact]
    public async Task WhenTheServerSaysNothing_OnlyTheAppThatWasDeployed_IsKnownToBeWithoutItsAddress()
    {
        _said.Clear();
        _answer = new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.ServerDidNotAnswer);

        await DeployedAsync(41);

        _store.Verify(s => s.RecordAsync(41, $"shop.{Domain}", new HttpsAppState(AppHttpsStates.Failed, ServerHttpsProblems.ServerDidNotAnswer), It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.RecordAsync(41, $"blog.{Domain}", It.IsAny<HttpsAppState>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(Domain, 1)]
    [InlineData(null, 0)]
    public async Task WhenTheServerChanged_NamesUnderAnotherDomainGo_AndTheOthersComeBack(string domain, int applied)
    {
        await Addresses().ServerChangedAsync(new Machine { Id = 41 }, domain, CancellationToken.None);

        _store.Verify(s => s.DropOnServerAsync(41, domain, It.IsAny<CancellationToken>()), Times.Once);
        _server.Verify(s => s.ApplyAppsAsync(It.IsAny<Machine>(), It.Is<HttpsApps>(a => a.WaitFor == null), It.IsAny<CancellationToken>()), Times.Exactly(applied));
    }

    [Theory]
    [InlineData("My Shop!", "acme", "Test", "my-shop", "my-shop-test")]
    [InlineData("商店", "Acme.Shop", "Test", "acme-shop", "acme-shop-test")]
    [InlineData("商店", "商店", "生产", "app")]
    [InlineData("squid-check", "shop", "Test", "shop", "shop-test")]        // the domain itself is checked with it
    [InlineData("Demo 1.2.3.4", "shop", "Test", "shop", "shop-test")]       // sslip.io would lead it to 1.2.3.4
    [InlineData("shop 1.2.3", "x", "4", "shop-1-2-3")]
    [InlineData("a-very-long-name-that-goes-on-and-on-for-ever", "x", "and an environment that is long", "a-very-long-name-that-goes-on-and-on-for", "a-very-long-name-that-goes-on-and-on-for-and-an-environment-t")]
    public void TheNames_AreNiceFirst_AndTheLastIsNobodyElses(string name, string packageId, string environment, params string[] expected)
    {
        var names = AppHostNames.For(name, packageId, environment, 7, 3, Domain);

        names.ShouldBe([.. expected.Append("app-p7-e3").Select(e => $"{e}.{Domain}")]);
        names.ShouldAllBe(n => n.Length - Domain.Length - 1 <= 63);
    }

    [Theory]
    [InlineData(41, true)]
    [InlineData(9, false)]      // the app is still where it was, and so is its name
    public async Task AfterAFailure_TheNameStays_AndItsServerIsToldWhatRunsNow(int machineId, bool told)
    {
        _row = Row("old-name", machineId: machineId, domain: machineId == 41 ? Domain : "other.example.com");

        await Addresses().DeployedAsync(App(41), succeeded: false, CancellationToken.None);

        Given(Times.Never());
        Dropped(Times.Never());
        (_applied != null).ShouldBe(told);
        _applied?.WaitFor.ShouldBeNull();
    }

    [Theory]
    [InlineData(false, 0, 1)]
    [InlineData(true, 1, 1)]        // a first deployment that is stopped can leave the app online
    public async Task BeforeTheContainersChange_ItIsNoted_AndAFirstNameIsGiven(bool isNew, int given, int noted)
    {
        _row = isNew ? null : Row("old-name", machineId: 9);

        await Addresses().DeployingAsync(App(41), CancellationToken.None);

        Given(Times.Exactly(given));
        Dropped(Times.Never());
        Expected(isNew ? 41 : 9, Times.Exactly(noted));
        _server.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task WithoutHttps_NothingIsNoted()
    {
        await Addresses().DeployingAsync(App(42), CancellationToken.None);

        Given(Times.Never());
        _schedule.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, AppHttpsStates.Ready, ServerHttpsStates.On, false)]
    [InlineData(false, AppHttpsStates.Failed, ServerHttpsStates.On, false)]
    [InlineData(false, AppHttpsStates.Waiting, ServerHttpsStates.On, true)]
    [InlineData(false, AppHttpsStates.Ready, ServerHttpsStates.Failed, true)]
    [InlineData(true, AppHttpsStates.Ready, ServerHttpsStates.On, true)]        // its containers can still change
    public async Task AServerIsToldAgainSoon_WhileSomethingIsOpen(bool isDeploying, string state, string server, bool again)
    {
        _row = Row("shop");
        _said[_row.Host] = new HttpsAppState(state);
        _answer = new HttpsProxyAnswer(server);
        _schedule.Setup(s => s.IsDeployingAsync(41, null, It.IsAny<CancellationToken>())).ReturnsAsync(isDeploying);

        await Addresses().ApplyDueAsync(41, CancellationToken.None);

        _schedule.Verify(s => s.TakeAsync(41, true, It.IsAny<CancellationToken>()), Times.Once);
        _applied.WaitFor.ShouldBeNull();
        Ended(again);
    }

    [Fact]
    public async Task TheDeploymentThatJustRan_IsNotWaitedFor()
    {
        _row = Row("shop");

        await DeployedAsync(41);

        _schedule.Verify(s => s.IsDeployingAsync(41, 900, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AServerSomebodyElseTook_IsLeftAlone()
    {
        _schedule.Setup(s => s.TakeAsync(41, true, It.IsAny<CancellationToken>())).ReturnsAsync((long?)null);

        await Addresses().ApplyDueAsync(41, CancellationToken.None);

        _server.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AServerThatCannotBeReached_IsNotAsked_AndLookedAtAgain(bool isThere)
    {
        var gone = Good();
        gone.IsDisabled = true;
        _machines.Setup(m => m.FindMachineAsync(1, 41, It.IsAny<CancellationToken>())).ReturnsAsync(isThere ? gone : null);

        await Addresses().ApplyDueAsync(41, CancellationToken.None);

        _server.VerifyNoOtherCalls();
        Ended(again: true);
    }

    [Fact]
    public async Task EachDueServer_IsQueuedOnItsOwn()
    {
        _schedule.Setup(s => s.FindDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([41, 42]);

        await Addresses().SweepAsync(CancellationToken.None);

        _jobs.Verify(j => j.Enqueue(It.IsAny<Expression<Func<IMediator, Task>>>(), It.IsAny<string>()), Times.Exactly(2));
        _server.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true, false, true, 1)]
    [InlineData(false, false, true, 0)]     // an ordinary project
    [InlineData(true, true, true, 1)]       // a failure can leave another container than before
    [InlineData(true, false, false, 0)]     // a runbook
    public async Task ADeploymentOfAnApp_IsLookedAt_BeforeAndAfter(bool isApp, bool failed, bool isDeployment, int times)
    {
        var addresses = new Mock<IAppAddresses>();
        addresses.Setup(a => a.DeployedAsync(It.IsAny<DeployedApp>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("the app is online all the same"));
        addresses.Setup(a => a.DeployingAsync(It.IsAny<DeployedApp>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("the app can come online all the same"));
        var ctx = new DeploymentTaskContext { ServerTaskId = 900, Project = new Project { Id = 7, Json = isApp ? _app.Json : "{}" }, Environment = _environment, Deployment = isDeployment ? new Deployment { EnvironmentId = 3 } : null, FailureEncountered = failed };
        ctx.AllTargetsContext.Add(new DeploymentTargetContext { Machine = new Machine { Id = 41 } });
        ctx.ExcludedByHealthTargets = [new Machine { Id = 42 }];

        await new ExpectAppAddressPhase(addresses.Object).ExecuteAsync(ctx, CancellationToken.None);
        await new GiveAppAddressPhase(addresses.Object).ExecuteAsync(ctx, CancellationToken.None);

        Func<DeployedApp, bool> isIt = app => app.App == ctx.Project && app.Environment == _environment && app.TaskId == 900 && app.Servers.Select(x => x.Id).SequenceEqual(new[] { 41, 42 });
        addresses.Verify(a => a.DeployingAsync(It.Is<DeployedApp>(x => isIt(x)), It.IsAny<CancellationToken>()), Times.Exactly(times));
        addresses.Verify(a => a.DeployedAsync(It.Is<DeployedApp>(x => isIt(x)), !failed, It.IsAny<CancellationToken>()), Times.Exactly(times));
    }

    [Fact]
    public void ItIsNoted_BeforeTheStepsRun_AndDone_AfterThem()
    {
        var steps = 500;

        new ExpectAppAddressPhase(null).Order.ShouldBeLessThan(steps);
        new GiveAppAddressPhase(null).Order.ShouldBeGreaterThan(steps);
    }

    [Fact]
    public async Task ATargetThatWasLeftOut_HasNoNewVersion()
    {
        var addresses = new Mock<IAppAddresses>();
        var ctx = new DeploymentTaskContext { Project = _app, Environment = _environment, Deployment = new Deployment { EnvironmentId = 3 } };
        ctx.AllTargetsContext.Add(new DeploymentTargetContext { Machine = new Machine { Id = 41 } });
        ctx.AllTargetsContext[0].Exclude("not reachable");

        await new GiveAppAddressPhase(addresses.Object).ExecuteAsync(ctx, CancellationToken.None);

        addresses.VerifyNoOtherCalls();
    }

    [Fact]
    public void WhatAPersonReadsOfAnApp_IsNeverEmpty_AndNamesNoCode()
    {
        foreach (var code in ServerHttpsProblems.All.Append(AppHttpsProblems.AppNotThere))
            ServerHttpsWords.OfApp(code, "shop.x").ShouldSatisfyAllConditions(w => w.ShouldEndWith("."), w => w.ShouldNotContain("_"));

        ServerHttpsWords.OfApp(null, "shop.x").ShouldBeNull();
    }
}
