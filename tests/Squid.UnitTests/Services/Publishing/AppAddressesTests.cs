using System.Linq;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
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
    private readonly Mock<IHttpsProxyOnServer> _server = new();
    private readonly Project _app = new() { Id = 7, Name = "Shop", Json = new PublishedProjectMarker("Acme.Shop", "dockerfile", "h").ToJson() };
    private readonly Environment _environment = new() { Id = 3, Name = "Production" };
    private readonly Dictionary<string, HttpsAppState> _said = new() { [$"shop.{Domain}"] = new HttpsAppState(AppHttpsStates.Ready) };
    private HttpsProxyAnswer _answer = new(ServerHttpsStates.On);
    private AppAddress _row;
    private HttpsApps _applied;

    public AppAddressesTests()
    {
        _https.Setup(h => h.FindAsync(41, It.IsAny<CancellationToken>())).ReturnsAsync(() => new ServerHttps { MachineId = 41, BaseDomain = Domain, State = ServerHttpsStates.On });
        _store.Setup(s => s.FindAsync(7, 3, It.IsAny<CancellationToken>())).ReturnsAsync(() => _row);
        _store.Setup(s => s.FindOnServerAsync(41, It.IsAny<CancellationToken>())).ReturnsAsync(() => [.. new[] { _row, Row("blog", 8) }.Where(r => r != null).Select(r => (r, r.ProjectId == 7 ? "Acme.Shop" : "blog"))]);
        _store.Setup(s => s.GiveAsync(It.IsAny<AppAddress>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync((AppAddress wanted, IReadOnlyList<string> hosts, CancellationToken _) => { wanted.Host = hosts[0]; return _row = wanted; });
        _server.Setup(s => s.ApplyAppsAsync(It.Is<Machine>(m => m.Id == 41), It.IsAny<HttpsApps>(), It.IsAny<CancellationToken>())).ReturnsAsync((Machine _, HttpsApps apps, CancellationToken _) => { _applied = apps; return new HttpsAppsAnswer(_answer, _said); });
    }

    private static AppAddress Row(string name, int projectId = 7, int machineId = 41, string domain = Domain) => new() { MachineId = machineId, ProjectId = projectId, EnvironmentId = 3, Host = $"{name}.{domain}", State = AppHttpsStates.Ready };

    private Task DeployedAsync(params int[] machineIds) => new AppAddresses(_https.Object, _store.Object, _server.Object).DeployedAsync(_app, _environment, machineIds.Select(id => new Machine { Id = id }).ToList(), CancellationToken.None);

    private void Dropped(Times times) => _store.Verify(s => s.DropAsync(7, 3, It.IsAny<CancellationToken>()), times);

    private void Given(Times times) => _store.Verify(s => s.GiveAsync(It.IsAny<AppAddress>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task ANewApp_GetsAName_AndTheServerIsToldOfAllItsApps()
    {
        await DeployedAsync(41);

        (_row.MachineId, _row.ProjectId, _row.EnvironmentId, _row.Host).ShouldBe((41, 7, 3, $"shop.{Domain}"));
        (_applied.Domain, _applied.WaitFor).ShouldBe((Domain, $"shop.{Domain}"));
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
        await new AppAddresses(_https.Object, _store.Object, _server.Object).ServerChangedAsync(new Machine { Id = 41 }, domain, CancellationToken.None);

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
    [InlineData(true, false, true, 1)]
    [InlineData(false, false, true, 0)]     // an ordinary project
    [InlineData(true, true, true, 0)]       // the version before is online, and still has its address
    [InlineData(true, false, false, 0)]     // a runbook
    public async Task AfterADeployment_OnlyAnAppThatIsOnline_IsLookedAt(bool isApp, bool failed, bool isDeployment, int times)
    {
        var addresses = new Mock<IAppAddresses>();
        addresses.Setup(a => a.DeployedAsync(It.IsAny<Project>(), It.IsAny<Environment>(), It.IsAny<IReadOnlyList<Machine>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("the app is online all the same"));
        var ctx = new DeploymentTaskContext { Project = new Project { Id = 7, Json = isApp ? _app.Json : "{}" }, Environment = _environment, Deployment = isDeployment ? new Deployment { EnvironmentId = 3 } : null, FailureEncountered = failed };
        ctx.AllTargetsContext.Add(new DeploymentTargetContext { Machine = new Machine { Id = 41 } });
        ctx.ExcludedByHealthTargets = [new Machine { Id = 42 }];

        await new GiveAppAddressPhase(addresses.Object).ExecuteAsync(ctx, CancellationToken.None);

        addresses.Verify(a => a.DeployedAsync(ctx.Project, _environment, It.Is<IReadOnlyList<Machine>>(m => m.Select(x => x.Id).SequenceEqual(new[] { 41, 42 })), It.IsAny<CancellationToken>()), Times.Exactly(times));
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
