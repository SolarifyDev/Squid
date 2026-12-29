using Mediator.Net;
using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Publishing.Https;
using Squid.Core.Settings.Publishing;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Events;
using Squid.Message.Models.Machines;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>When https of a server may be turned on or off, and what is said of it afterwards.</summary>
public class ServerHttpsServiceTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 8, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<IAppPlacementDataProvider> _machines = new();
    private readonly Mock<IServerHttpsStore> _store = new();
    private readonly Mock<IHttpsProxyOnServer> _server = new();
    private readonly Mock<IAppAddresses> _addresses = new();
    private readonly Mock<IAppAddressStore> _names = new();
    private readonly Mock<ISquidBackgroundJobClient> _jobs = new();
    private readonly Mock<IEventService> _events = new();
    private readonly Mock<ICurrentUser> _user = new();
    private readonly Mock<TimeProvider> _time = new();
    private readonly HttpsProxySetting _setting = new();
    private readonly Machine _machine = new() { Id = 41, SpaceId = 1, Name = "web-01", Endpoint = """{"CommunicationStyle":"TentaclePolling"}""", EnvironmentIds = "[1]", Roles = """["web"]""", HealthStatus = MachineHealthStatus.Healthy };
    private ServerHttps _row;

    public ServerHttpsServiceTests()
    {
        _machines.Setup(m => m.FindMachineAsync(1, 41, It.IsAny<CancellationToken>())).ReturnsAsync(_machine);
        _store.Setup(s => s.FindAsync(41, It.IsAny<CancellationToken>())).ReturnsAsync(() => _row);
        _store.Setup(s => s.BeginAsync(It.IsAny<ServerHttps>(), It.IsAny<CancellationToken>())).ReturnsAsync((ServerHttps wanted, CancellationToken _) => { wanted.Attempt = (_row?.Attempt ?? 0) + 1; _row = wanted; return wanted.Attempt; });
        _names.Setup(n => n.FindOnServerAsync(41, It.IsAny<CancellationToken>())).ReturnsAsync([new AppAddress { Host = "shop.apps.example.com" }, new AppAddress { Host = "blog.apps.example.com" }]);
        _user.Setup(u => u.Id).Returns(5);
        _time.Setup(t => t.GetUtcNow()).Returns(Now);
    }

    private ServerHttpsService Service() => new(_machines.Object, _store.Object, _server.Object, _addresses.Object, _names.Object, _jobs.Object, _events.Object, _user.Object, _setting, _time.Object);

    private Task<ServerHttpsDto> TurnOnAsync(string domain = "Apps.Example.com", bool accepted = true) => Service().TurnOnAsync(new TurnOnServerHttpsCommand { SpaceId = 1, MachineId = 41, BaseDomain = domain, Accepted = accepted }, CancellationToken.None);

    private Task<ServerHttpsDto> TurnOffAsync() => Service().TurnOffAsync(new TurnOffServerHttpsCommand { SpaceId = 1, MachineId = 41 }, CancellationToken.None);

    private Task ApplyAsync(int attempt) => Service().ApplyAsync(new ApplyServerHttpsCommand { MachineId = 41, Attempt = attempt }, CancellationToken.None);

    private void Has(string state, int attempt = 3, string code = null, string detail = null, TimeSpan ago = default) => _row = new ServerHttps { SpaceId = 1, MachineId = 41, BaseDomain = "apps.example.com", State = state, Attempt = attempt, ResultCode = code, ResultDetail = detail, ChangedDate = Now - ago };

    private void Queued(Times times) => _jobs.Verify(j => j.Enqueue(It.IsAny<Expression<Func<IMediator, Task>>>(), It.IsAny<string>()), times);

    private async Task RefusedAsync(Func<Task> action, string reason)
    {
        var before = _row;

        (await Should.ThrowAsync<ServerHttpsRefusedException>(action)).Reason.ShouldContain(reason);

        _row.ShouldBeSameAs(before);
        Queued(Times.Never());
    }

    [Fact]
    public async Task TurningItOn_IsNoted_Queued_AndInTheHistory()
    {
        var said = await TurnOnAsync();

        (said.State, said.BaseDomain, said.Code, said.Refusal).ShouldBe((ServerHttpsStates.Starting, "apps.example.com", null, null));
        (_row.ChangedBy, _row.ChangedDate, _row.SpaceId).ShouldBe((5, Now, 1));
        Queued(Times.Once());
        _events.Verify(e => e.RecordAsync(It.Is<RecordEventRequest>(r => r.MachineId == 41 && ((DocumentEventReferences)r.References).Changes.Single().NewValue == "turned on for *.apps.example.com"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public Task WithoutAYes_ItSaysWhatThePersonAgreesTo() => RefusedAsync(() => TurnOnAsync(accepted: false), ServerHttpsService.Terms);

    [Fact]
    public void TheTerms_NameEverything() => ServerHttpsService.Terms.ShouldSatisfyAllConditions(t => t.ShouldContain("80 and 443"), t => t.ShouldContain("ufw"), t => t.ShouldContain("public certificate logs for good"), t => t.ShouldContain(HttpsDomains.NamesFromIp), t => t.ShouldContain("Let's Encrypt, whose terms"));

    [Fact]
    public async Task AServerThatCannotRunApps_IsRefused_ButCanGiveBackItsPorts()
    {
        _machine.HealthStatus = MachineHealthStatus.Unavailable;
        await RefusedAsync(() => TurnOnAsync(), "web-01 cannot give apps an address now. Squid cannot reach it.");
        (await Service().GetAsync(1, 41, CancellationToken.None)).Refusal.ShouldBe("Squid cannot reach it.");

        Has(ServerHttpsStates.On);
        (await TurnOffAsync()).State.ShouldBe(ServerHttpsStates.Stopping);
    }

    [Theory]
    [InlineData(ServerHttpsStates.On, "apps.example.com", true)]
    [InlineData(ServerHttpsStates.On, "other.example.com", false)]
    [InlineData(ServerHttpsStates.Failed, "other.example.com", true, ServerHttpsProblems.NameNotFound)]
    [InlineData(ServerHttpsStates.Failed, "other.example.com", true, ServerHttpsProblems.PortTaken)]
    [InlineData(ServerHttpsStates.Failed, "other.example.com", false, ServerHttpsProblems.ServerDidNotAnswer)]     // it may be on
    [InlineData(ServerHttpsStates.Failed, "other.example.com", false, ServerHttpsProblems.Unknown)]
    [InlineData(ServerHttpsStates.Failed, "apps.example.com", true, ServerHttpsProblems.Unknown)]
    [InlineData(ServerHttpsStates.Starting, "other.example.com", false)]
    public async Task AnotherDomain_IsTakenOnlyWhenHttpsIsReallyOff(string state, string domain, bool taken, string code = null)
    {
        Has(state, code: code);

        if (taken) (await TurnOnAsync(domain)).BaseDomain.ShouldBe(domain);
        else await RefusedAsync(() => TurnOnAsync(domain), "the apps have names under apps.example.com");
    }

    [Fact]
    public async Task WhileTheServerWorks_NothingElseIsTaken()
    {
        Has(ServerHttpsStates.Starting);
        _store.Setup(s => s.BeginAsync(It.IsAny<ServerHttps>(), It.IsAny<CancellationToken>())).ReturnsAsync((int?)null);

        await RefusedAsync(() => TurnOnAsync(), "still working on the last change");
        await RefusedAsync(TurnOffAsync, "still working on the last change");
    }

    [Fact]
    public async Task TurningOffWhatIsOff_DoesNothing()
    {
        (await TurnOffAsync()).State.ShouldBe(ServerHttpsStates.Off);

        Queued(Times.Never());
    }

    [Fact]
    public async Task WhatCannotBeQueued_IsNotLeftWorking()
    {
        _jobs.Setup(j => j.Enqueue(It.IsAny<Expression<Func<IMediator, Task>>>(), It.IsAny<string>())).Throws(new InvalidOperationException("no storage"));

        await TurnOnAsync();

        _store.Verify(s => s.EndAsync(41, 1, new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.Interrupted, null), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(ServerHttpsStates.Starting)]
    [InlineData(ServerHttpsStates.Stopping)]
    public async Task TheJob_DoesWhatWasAsked_AndNotesTheAnswer(string state)
    {
        var answer = new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.PortTaken, "80");
        _server.Setup(s => s.TurnOnAsync(_machine, "apps.example.com", It.IsAny<CancellationToken>())).ReturnsAsync(answer);
        _server.Setup(s => s.TurnOffAsync(_machine, It.IsAny<CancellationToken>())).ReturnsAsync(answer);
        Has(state);

        await ApplyAsync(3);

        _server.Verify(s => s.TurnOnAsync(_machine, "apps.example.com", It.IsAny<CancellationToken>()), Times.Exactly(state == ServerHttpsStates.Starting ? 1 : 0));
        _server.Verify(s => s.TurnOffAsync(_machine, It.IsAny<CancellationToken>()), Times.Exactly(state == ServerHttpsStates.Stopping ? 1 : 0));
        _store.Verify(s => s.EndAsync(41, 3, answer, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(ServerHttpsStates.Starting, 2, 0)]      // somebody asked for something else since
    [InlineData(ServerHttpsStates.On, 3, 0)]            // delivered a second time
    [InlineData(ServerHttpsStates.Failed, 3, 0)]
    [InlineData(ServerHttpsStates.Starting, 3, 16)]     // so late that a person may have asked again
    [InlineData(null, 3, 0)]
    public async Task AJobThatIsOver_DoesNothingOnTheServer(string state, int attempt, int minutesAgo)
    {
        if (state != null) Has(state, ago: TimeSpan.FromMinutes(minutesAgo));

        await ApplyAsync(attempt);

        _server.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(ServerHttpsStates.Starting, ServerHttpsStates.On, true, "apps.example.com")]
    [InlineData(ServerHttpsStates.Stopping, ServerHttpsStates.Off, true, null)]
    [InlineData(ServerHttpsStates.Starting, ServerHttpsStates.On, false, "none")]       // somebody asked for something else since
    [InlineData(ServerHttpsStates.Starting, ServerHttpsStates.Failed, true, "none")]    // the names are still there when it works again
    [InlineData(ServerHttpsStates.Stopping, ServerHttpsStates.Failed, true, "none")]
    public async Task TheAppsFollow_OnlyWhatReallyHappened(string asked, string ended, bool isLast, string domain)
    {
        _server.Setup(s => s.TurnOnAsync(_machine, "apps.example.com", It.IsAny<CancellationToken>())).ReturnsAsync(new HttpsProxyAnswer(ended));
        _server.Setup(s => s.TurnOffAsync(_machine, It.IsAny<CancellationToken>())).ReturnsAsync(new HttpsProxyAnswer(ended));
        _store.Setup(s => s.EndAsync(41, 3, It.IsAny<HttpsProxyAnswer>(), It.IsAny<CancellationToken>())).ReturnsAsync(isLast);
        Has(asked);

        await ApplyAsync(3);

        if (domain != "none") _addresses.Verify(a => a.ServerChangedAsync(_machine, domain, It.IsAny<CancellationToken>()), Times.Once);
        _addresses.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ThePersonSees_WhichNamesStop()
    {
        Has(ServerHttpsStates.On);

        (await Service().GetAsync(1, 41, CancellationToken.None)).Names.ShouldBe(["blog.apps.example.com", "shop.apps.example.com"]);
    }

    // 15 minutes until a person may ask again, and the script may take 10.
    [Theory]
    [InlineData(300, true)]
    [InlineData(301, false)]
    public async Task AJobThatCouldStillRunWhenAPersonAsksAgain_IsNotBegun(int secondsAgo, bool begins)
    {
        _server.Setup(s => s.TurnOnAsync(_machine, "apps.example.com", It.IsAny<CancellationToken>())).ReturnsAsync(new HttpsProxyAnswer(ServerHttpsStates.On));
        Has(ServerHttpsStates.Starting, ago: TimeSpan.FromSeconds(secondsAgo));

        await ApplyAsync(3);

        _server.Verify(s => s.TurnOnAsync(_machine, "apps.example.com", It.IsAny<CancellationToken>()), begins ? Times.Once() : Times.Never());
        var noted = begins ? new HttpsProxyAnswer(ServerHttpsStates.On) : new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.Interrupted);
        _store.Verify(s => s.EndAsync(41, 3, noted, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(ServerHttpsStates.Starting, 14, ServerHttpsStates.Starting, null)]
    [InlineData(ServerHttpsStates.Starting, 16, ServerHttpsStates.Failed, ServerHttpsProblems.Interrupted)]
    [InlineData(ServerHttpsStates.On, 16, ServerHttpsStates.On, null)]
    public async Task WhatNobodyWorksOnAnyMore_IsNotShownAsGoingOn(string state, int minutesAgo, string shown, string code)
    {
        Has(state, ago: TimeSpan.FromMinutes(minutesAgo));

        var said = await Service().GetAsync(1, 41, CancellationToken.None);

        (said.State, said.Code).ShouldBe((shown, code));
    }

    [Theory]
    [InlineData(ServerHttpsStates.On, ServerHttpsProblems.PortTaken, "already used by nginx")]
    [InlineData(ServerHttpsStates.Stopping, null, null)]
    [InlineData(ServerHttpsStates.Failed, ServerHttpsProblems.NoDocker, "Docker on the server does not answer")]
    public async Task WhatTheLastLookFound_CountsOnlyWhileItIsOn(string state, string code, string message)
    {
        Has(state, code: state == ServerHttpsStates.Failed ? ServerHttpsProblems.NoDocker : null);
        (_row.WebServerCode, _row.WebServerDetail, _row.CheckedDate) = (ServerHttpsProblems.PortTaken, "80 nginx", Now);

        var said = await Service().GetAsync(1, 41, CancellationToken.None);

        (said.State, said.Code, said.CheckedDate).ShouldBe((state, code, Now));
        if (message == null) said.Message.ShouldBeNull(); else said.Message.ShouldContain(message);
    }

    [Theory]
    [InlineData(ServerHttpsStates.On, "caddy:older", true)]
    [InlineData(ServerHttpsStates.On, null, false)]         // not looked at yet
    [InlineData(ServerHttpsStates.On, "", false)]           // the one Squid has
    [InlineData(ServerHttpsStates.Starting, "caddy:older", false)]
    public async Task ANewerWebServer_IsOffered_OnlyWhenItIsKnownThatAnotherRuns(string state, string image, bool offered)
    {
        Has(state);
        _row.WebServerImage = image == "" ? _setting.Image : image;

        (await Service().GetAsync(1, 41, CancellationToken.None)).HasNewerWebServer.ShouldBe(offered);
    }

    // A look that finds nothing wrong does not take back what the person was told of their last click.
    [Fact]
    public async Task ANewerWebServerThatDidNotStart_IsSaid_WhileItIsOn()
    {
        Has(ServerHttpsStates.On, code: ServerHttpsProblems.WebServerNotRenewed);

        (await Service().GetAsync(1, 41, CancellationToken.None)).ShouldSatisfyAllConditions(h => h.State.ShouldBe(ServerHttpsStates.On), h => h.Message.ShouldContain("the one before runs on"));
    }

    [Fact]
    public async Task AServerOfAnotherSpace_IsNotThere() => await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => Service().GetAsync(2, 41, CancellationToken.None));

    [Fact]
    public void EveryProblem_HasWordsOfItsOwn()
    {
        var words = ServerHttpsProblems.All.Select(code => ServerHttpsWords.Of(code, "80 nginx", "apps.example.com")).ToList();

        words.ShouldBeUnique();
        words.ShouldAllBe(w => w.EndsWith(".") || w.EndsWith("nginx"));
        ServerHttpsWords.Of(ServerHttpsProblems.PortTaken, "80 nginx", "apps.example.com").ShouldStartWith("Port 80 on the server is already used by nginx,");
        ServerHttpsWords.Of(ServerHttpsProblems.PortTaken, "443", "apps.example.com").ShouldStartWith("Port 443 on the server is already used by another program,");
        ServerHttpsWords.Of(null, null, null).ShouldBeNull();
        ServerHttpsWords.Of(ServerHttpsProblems.NotOurs, "container squid-proxy, network squid-proxy, volume squid-proxy-data", "x").ShouldContain("with: docker rm -f squid-proxy && docker network rm squid-proxy && docker volume rm squid-proxy-data. Then try again.");
        ServerHttpsWords.Of(ServerHttpsProblems.ServerDidNotAnswer, "It may be busy with a deployment.", "x").ShouldBe("The server did not say how it went: It may be busy with a deployment. Ports 80 and 443 of the server may be open now. Try again, or turn https off, which closes them.");
        ServerHttpsWords.Of(ServerHttpsProblems.Interrupted, null, "x").ShouldContain("turn https off, which closes them");
    }

    [Theory]
    [InlineData("apps.example.com", null, "apps.example.com")]
    [InlineData(" Apps.Example.COM ", "", "apps.example.com")]
    [InlineData("203-0-114-7.sslip.io", null, "203-0-114-7.sslip.io")]
    [InlineData("xn--bcher-kva.example", null, "xn--bcher-kva.example")]
    [InlineData(null, "198.12.34.56", "198-12-34-56.sslip.io")]
    [InlineData("*.apps.example.com", null, null)]
    [InlineData("https://apps.example.com", null, null)]
    [InlineData("apps.example.com:8080", null, null)]
    [InlineData("apps.example.com {", null, null)]
    [InlineData("apps.example.com\nevil", null, null)]
    [InlineData("-apps.example.com", null, null)]
    [InlineData("localhost", null, null)]
    [InlineData("10.0.0.1", null, null)]
    [InlineData("", "", null)]
    [InlineData("apps.example.com", "198.12.34.56", null)]
    [InlineData(null, "10.0.0.1", null)]
    [InlineData(null, "127.0.0.1", null)]
    [InlineData(null, "2001:db8::1", null)]
    [InlineData(null, "0306.12.34.56", null)]
    [InlineData(null, "198.12", null)]
    public void OnlyADomainOrAPublicAddress_IsTaken(string domain, string ip, string stored)
    {
        if (stored == null) Should.Throw<ServerHttpsRefusedException>(() => HttpsDomains.Read(domain, ip));
        else HttpsDomains.Read(domain, ip).ShouldBe(stored);
    }

    [Fact]
    public void ADomainTooLongForTheNamesUnderIt_IsRefused()
    {
        var label = new string('a', 62) + ".";

        HttpsDomains.Read(label + label + label[..56] + ".com", null).Length.ShouldBeLessThanOrEqualTo(HttpsDomains.MaxLength);
        Should.Throw<ServerHttpsRefusedException>(() => HttpsDomains.Read(label + label + label + "com", null));
    }
}
