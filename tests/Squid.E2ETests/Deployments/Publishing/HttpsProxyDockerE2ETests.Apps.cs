using System.Net.Http;
using Moq;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Shouldly;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Https;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Machines;
using Squid.Message.Models.Publishing;
using Xunit;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// Apps get their names. Fidelity tier: HIGH. The apps are published by the real recipe's script, and the web server is the real Caddy as turning https on leaves it, except that it makes the certificates itself
/// and has a free port instead of 80 and 443: so these tests need nothing from outside. Only the rows of the database are kept in a list.
/// </summary>
public sealed partial class HttpsProxyDockerE2ETests
{
    private const string OwnIssuer = "Caddy Local Authority";

    // The longest an older agent takes until Squid knows that the script of the deployment has ended.
    private static readonly TimeSpan AgentDelay = TimeSpan.FromSeconds(10);

    private readonly NamesInAList _names = new();
    private readonly CountingSchedule _schedule = new();
    private int _httpsPort;

    private void StartWebServer()
    {
        var owner = $"squid.https=e2e/{_machine.Id}";

        DockerWorks("network", "create", "--label", owner, "squid-proxy");
        foreach (var volume in new[] { "squid-proxy-config", "squid-proxy-data" }) DockerWorks("volume", "create", "--label", owner, volume);

        var image = new Core.Settings.Publishing.HttpsProxySetting().Image;
        DockerWorks("run", "--rm", "-v", "squid-proxy-config:/etc/caddy", "--entrypoint", "sh", image, "-c", $"mkdir -p /etc/caddy/apps; printf '{{\n\tlocal_certs\n\tskip_install_trust\n}}\nimport /etc/caddy/apps/*.caddy\n' > /etc/caddy/Caddyfile; printf '{Domain}' > /etc/caddy/squid-domain");
        DockerWorks("run", "-d", "--name", "squid-proxy", "--label", owner, "--network", "squid-proxy", "-p", "127.0.0.1::443", "-v", "squid-proxy-config:/etc/caddy", "-v", "squid-proxy-data:/data", image);

        _httpsPort = int.Parse(Docker("port", "squid-proxy", "443/tcp").Output.Trim().Split(':')[^1]);
    }

    private static async Task PublishAsync(PublishedApp app, string content, string version = "1.0.0")
    {
        var run = await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp(content), version);

        run.ExitCode.ShouldBe(0, run.Describe("the app was not published"));
    }

    // What the deployment does once the script has ended.
    private async Task<AppAddress> DeployedAsync(PublishedApp app, string name, params Machine[] servers)
    {
        var project = new Project { Id = app.ProjectId, Name = name, Json = new PublishedProjectMarker(app.PackageId, DockerfileRecipe.RecipeKind, "h").ToJson() };
        var deployed = new DeployedApp(project, new Environment { Id = app.EnvironmentId, Name = "Production" }, servers.Length == 0 ? [_machine] : servers, 1);

        await new AppAddresses(new OnServer(Domain), _names, _schedule, Proxy, null, null).DeployedAsync(deployed, true, CancellationToken.None);

        return await _names.FindAsync(app.ProjectId, app.EnvironmentId, CancellationToken.None);
    }

    private Task<string> AtItsNameAsync(string name) => AnswerOfAsync($"{name}.{Domain}", _httpsPort, OwnIssuer);

    // Without trying again: an error a visitor would see is one here.
    private async Task<List<(string Answer, TimeSpan Took)>> VisitAsync(string name, CancellationToken stop)
    {
        using var client = Visitor($"{name}.{Domain}", _httpsPort, OwnIssuer, TimeSpan.FromMinutes(2));
        var seen = new List<(string, TimeSpan)>();

        while (!stop.IsCancellationRequested)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            seen.Add((await client.GetStringAsync($"https://{name}.{Domain}/", CancellationToken.None), clock.Elapsed));
            await Task.Delay(100, CancellationToken.None);
        }

        return seen;
    }

    private static bool IsJoined(string container) => Docker("inspect", "--format", "{{json .NetworkSettings.Networks}}", container).Output.Contains("\"squid-proxy\"");

    private static string Sites() => Docker("exec", "squid-proxy", "cat", "/etc/caddy/apps/squid.caddy").Output;

    [Fact]
    public async Task AnApp_AnswersAtItsName_AlsoTheNextVersion_AndGoingBackToOneFromBeforeHttps()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();
        await PublishAsync(app, "one");
        StartWebServer();

        var address = await DeployedAsync(app, "My Shop");
        (address.Host, address.State, address.ProblemCode).ShouldBe(($"my-shop.{Domain}", AppHttpsStates.Ready, null), _server.LastOutput);
        (await AtItsNameAsync("my-shop")).ShouldBe("one");

        // Who comes while the new version takes over waits, and sees no error.
        using var stop = new CancellationTokenSource();
        var visits = VisitAsync("my-shop", stop.Token);
        await PublishAsync(app, "two", "1.0.1");
        await Task.Delay(AgentDelay);
        IsJoined(app.ContainerName).ShouldBeFalse("the app's own script knows nothing of https, whichever release it is of");
        await DeployedAsync(app, "My Shop");
        (await AtItsNameAsync("my-shop")).ShouldBe("two");
        await stop.CancelAsync();
        var seen = await visits;
        seen.Select(v => v.Answer).Distinct().ShouldBe(["one", "two"]);
        _output.WriteLine($"{seen.Count} visits, the longest took {seen.Max(v => v.Took).TotalSeconds:0.0} s");
        (await app.GetAsync("/")).ShouldBe("two", "its other address stays");
    }

    [Fact]
    public async Task HowTheWebServerIs_IsSeen_AndNothingIsStarted()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();
        await PublishAsync(app, "one");
        StartWebServer();
        var address = await DeployedAsync(app, "looked at");
        address.ProblemCode.ShouldBeNull(_server.LastOutput);

        // The certificates it makes itself are for some hours.
        var later = new Mock<TimeProvider>();
        later.Setup(t => t.GetUtcNow()).Returns(DateTimeOffset.UtcNow.AddHours(11));
        var apps = new HttpsApps(Domain, 1_000, [new HttpsApp($"app-p{app.ProjectId}-e{app.EnvironmentId}", app.ContainerName, address.Host)], null);
        var ending = await new HttpsProxyOnServer(_server, new ServiceMessageParser(), new ThisInstallation(), _setting, later.Object).ApplyAppsAsync(_machine, apps, CancellationToken.None);
        ending.Apps[address.Host].ShouldBe(new HttpsAppState(AppHttpsStates.Ready, AppHttpsProblems.CertificateEnding), _server.LastOutput);

        DockerWorks("stop", "squid-proxy");
        (await Proxy.ApplyAppsAsync(_machine, apps, CancellationToken.None)).Server.Code.ShouldBeOneOf(ServerHttpsProblems.WebServerStopped, ServerHttpsProblems.PortTaken);
        Docker("inspect", "--format", "{{.State.Status}}", "squid-proxy").Output.Trim().ShouldBe("exited");

        DockerWorks("rm", "squid-proxy");
        (await Proxy.ApplyAppsAsync(_machine, apps, CancellationToken.None)).Server.Code.ShouldBe(ServerHttpsProblems.WebServerGone);
        IsThere("container", "squid-proxy").ShouldBeFalse();
        (await app.GetAsync("/")).ShouldBe("one", "its other address stays");
    }

    private void BuildWebServer(string image, string lines)
    {
        File.WriteAllText(Path.Combine(_root, "Dockerfile"), $"FROM {new Core.Settings.Publishing.HttpsProxySetting().Image}\n{lines}\n");

        var build = Run("docker", ["build", "-t", image, _root], null, TimeSpan.FromMinutes(3));
        build.ExitCode.ShouldBe(0, build.Describe($"{image} was not built"));
    }

    [Fact]
    public async Task ANewerWebServer_TakesOver_AndOneThatDoesNotStart_GivesWayToTheOneBefore()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();
        await PublishAsync(app, "one");
        StartWebServer();
        await DeployedAsync(app, "renewed");
        var newer = _setting.Image;
        BuildWebServer(newer, "LABEL newer=yes");
        BuildWebServer(BrokenImage, "RUN printf '#!/bin/sh\\n[ \"$1\" = validate ]\\n' > /usr/bin/caddy");

        var renewed = await TurnOnAsync();
        renewed.ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.On), _server.LastOutput);
        Docker("inspect", "--format", "{{.Config.Image}}", "squid-proxy").Output.Trim().ShouldBe(newer);
        (await AnswerOfAsync($"renewed.{Domain}", 443, OwnIssuer)).ShouldBe("one", "neither the app nor its name changed");

        _setting.Image = BrokenImage;
        var stayed = await TurnOnAsync();
        stayed.ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.On, ServerHttpsProblems.WebServerNotRenewed), _server.LastOutput);
        Docker("inspect", "--format", "{{.Config.Image}}", "squid-proxy").Output.Trim().ShouldBe(newer);
        (await AnswerOfAsync($"renewed.{Domain}", 443, OwnIssuer)).ShouldBe("one");
    }

    [Fact]
    public async Task OfAnAppWithParts_OnlyThePublicOneJoins()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp { Parts = [new AppPart { Name = "web", Public = true, Port = 8080 }, new AppPart { Name = "db" }] };
        await PublishAsync(app, "in parts");
        StartWebServer();

        (await DeployedAsync(app, "parts")).State.ShouldBe(AppHttpsStates.Ready, _server.LastOutput);

        (await AtItsNameAsync("parts")).ShouldBe("in parts");
        (IsJoined(app.ContainerName), IsJoined(app.PartContainer("db"))).ShouldBe((true, false));
    }

    [Fact]
    public async Task AnAppWithoutANameAnyMore_LeavesAndRunsOn_AndTheOthersStay()
    {
        if (!DockerHost.IsUsable()) return;

        using var shop = new PublishedApp();
        using var blog = new PublishedApp();
        await PublishAsync(shop, "the shop");
        await PublishAsync(blog, "the blog");
        StartWebServer();
        await DeployedAsync(shop, "shop");
        await DeployedAsync(blog, "blog");
        (await AtItsNameAsync("shop")).ShouldBe("the shop");

        await _names.DropAsync(shop.ProjectId, shop.EnvironmentId, CancellationToken.None);
        await DeployedAsync(blog, "blog");

        (IsJoined(shop.ContainerName), IsJoined(blog.ContainerName)).ShouldBe((false, true));
        Sites().ShouldNotContain("shop.");
        (await shop.GetAsync("/")).ShouldBe("the shop");
        (await AtItsNameAsync("blog")).ShouldBe("the blog");
    }

    [Fact]
    public async Task AContainerOfSomebodyElse_IsNeverJoined()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();
        StartWebServer();
        DockerWorks("run", "-d", "--name", app.ContainerName, "--label", "squid.app=another", "-p", "127.0.0.1::8080", BuiltImage, "httpd", "-f", "-p", "8080");

        var address = await DeployedAsync(app, "shop");

        (address.State, address.ProblemCode).ShouldBe((AppHttpsStates.Failed, AppHttpsProblems.AppNotThere), _server.LastOutput);
        IsJoined(app.ContainerName).ShouldBeFalse();
        Sites().ShouldNotContain("shop.");
    }

    [Fact]
    public async Task NamesTheWebServerRefuses_AreTakenBack_AndTheOthersGoOn()
    {
        if (!DockerHost.IsUsable()) return;

        using var shop = new PublishedApp();
        using var blog = new PublishedApp();
        await PublishAsync(shop, "the shop");
        await PublishAsync(blog, "the blog");
        StartWebServer();
        await DeployedAsync(shop, "shop");
        var before = Sites();

        // Somebody's own file with a mistake: the web server then takes no new settings at all.
        DockerWorks("exec", "squid-proxy", "sh", "-c", "echo 'x.example { nonsense' > /etc/caddy/apps/theirs.caddy");
        var address = await DeployedAsync(blog, "blog");

        address.State.ShouldBe(AppHttpsStates.Failed, _server.LastOutput);
        Sites().ShouldBe(before);
        (await AtItsNameAsync("shop")).ShouldBe("the shop");
    }

    private Task<HttpsAppsAnswer> ApplyAsync(long revision, params HttpsApp[] apps) => Proxy.ApplyAppsAsync(_machine, new HttpsApps(Domain, revision, apps, null), CancellationToken.None);

    [Theory]
    [InlineData("shop.example.com")]
    [InlineData("a.b." + Domain)]
    [InlineData("shop{." + Domain)]
    [InlineData("-shop." + Domain)]
    [InlineData("blog." + Domain)]      // the name of another
    public async Task ANameThatIsNotRight_IsSaidOfItsApp_AndTheOthersAreServed(string name)
    {
        if (!DockerHost.IsUsable()) return;

        using var blog = new PublishedApp();
        await PublishAsync(blog, "the blog");
        StartWebServer();
        var good = new HttpsApp("app-p1-e1", blog.ContainerName, $"blog.{Domain}");

        // The certificate is there with the second try.
        await ApplyAsync(1, good);
        (await AtItsNameAsync("blog")).ShouldBe("the blog");
        var answer = await ApplyAsync(2, good, new HttpsApp("app-p2-e1", "squid-x-p2-e1", name));

        answer.Server.State.ShouldBe(ServerHttpsStates.On, _server.LastOutput);
        answer.Apps[name].State.ShouldBe(name == good.Host ? AppHttpsStates.Ready : AppHttpsStates.Failed, _server.LastOutput);
        answer.Apps[good.Host].State.ShouldBe(AppHttpsStates.Ready, _server.LastOutput);
        (await AtItsNameAsync("blog")).ShouldBe("the blog");
    }

    [Fact]
    public async Task OnlyANewerWholeListForThisDomain_ChangesTheNames()
    {
        if (!DockerHost.IsUsable()) return;

        using var shop = new PublishedApp();
        await PublishAsync(shop, "the shop");
        StartWebServer();
        var app = new HttpsApp("app-p1-e1", shop.ContainerName, $"shop.{Domain}");
        (await ApplyAsync(5, app)).Server.State.ShouldBe(ServerHttpsStates.On, _server.LastOutput);
        var before = Sites();
        before.ShouldContain("shop.");

        // An older list, that comes late.
        var older = await ApplyAsync(4);
        (older.Server.State, older.Apps.Count).ShouldBe((ServerHttpsStates.On, 0), _server.LastOutput);
        Sites().ShouldBe(before);

        // One line of it was lost on the way.
        var cut = HttpsProxyOnServer.AppsScript($"e2e/{_machine.Id}", new HttpsApps(Domain, 6, [app], null), new Core.Settings.Publishing.HttpsProxySetting()).Replace("APP_COUNT=1", "APP_COUNT=2");
        (await _server.RunAsync(_machine, cut, Squid.Message.Models.Deployments.Execution.ScriptSyntax.Bash, CancellationToken.None)).Success.ShouldBeFalse();
        Sites().ShouldBe(before);

        (await Proxy.ApplyAppsAsync(_machine, new HttpsApps("other.example.com", 7, [], null), CancellationToken.None)).Server.State.ShouldBe(ServerHttpsStates.Failed);
        Sites().ShouldBe(before);

        // What cannot be read is not taken for empty.
        DockerWorks("exec", "squid-proxy", "sh", "-c", "mv /etc/caddy/apps/squid.caddy /etc/caddy/kept && mkdir /etc/caddy/apps/squid.caddy");
        (await ApplyAsync(8)).Server.State.ShouldBe(ServerHttpsStates.Failed, _server.LastOutput);
        IsJoined(shop.ContainerName).ShouldBeTrue();
        DockerWorks("exec", "squid-proxy", "sh", "-c", "rmdir /etc/caddy/apps/squid.caddy && mv /etc/caddy/kept /etc/caddy/apps/squid.caddy");

        (await ApplyAsync(9)).Server.State.ShouldBe(ServerHttpsStates.On, _server.LastOutput);
        Sites().ShouldNotContain("shop.");
        IsJoined(shop.ContainerName).ShouldBeFalse();
    }

    [Fact]
    public async Task AnAppThatDoesNotAnswerAtItsName_IsNotSaidToBeReady()
    {
        if (!DockerHost.IsUsable()) return;

        using var shop = new PublishedApp();
        await PublishAsync(shop, "the shop");
        StartWebServer();
        (await DeployedAsync(shop, "shop")).State.ShouldBe(AppHttpsStates.Ready, _server.LastOutput);

        DockerWorks("stop", "-t", "1", shop.ContainerName);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        (await ApplyAsync(100, new HttpsApp($"app-p{shop.ProjectId}-e{shop.EnvironmentId}", shop.ContainerName, $"shop.{Domain}"))).Apps[$"shop.{Domain}"].ShouldBe(new HttpsAppState(AppHttpsStates.Failed, AppHttpsProblems.AppNotThere), _server.LastOutput);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(45), "the web server itself waits a minute for an app; asking it does not");
    }

    private sealed class CountingSchedule : IAppAddressSchedule
    {
        private long _revision;

        public Task ExpectChangeAsync(IReadOnlyCollection<int> machineIds, CancellationToken ct) => Task.CompletedTask;

        public Task<List<int>> FindDueAsync(int atMost, CancellationToken ct) => throw new NotSupportedException();

        public Task<long?> TakeAsync(int machineId, bool onlyWhenDue, CancellationToken ct) => Task.FromResult<long?>(++_revision);

        public Task<bool> IsDeployingAsync(int machineId, int? exceptTaskId, CancellationToken ct) => Task.FromResult(false);

        public Task EndAsync(int machineId, long revision, bool again, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class OnServer(string domain) : IServerHttpsStore
    {
        public Task<ServerHttps> FindAsync(int machineId, CancellationToken ct) => Task.FromResult(new ServerHttps { MachineId = machineId, BaseDomain = domain, State = ServerHttpsStates.On });

        public Task<int?> BeginAsync(ServerHttps wanted, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> EndAsync(int machineId, int attempt, HttpsProxyAnswer answer, CancellationToken ct) => throw new NotSupportedException();

        public Task RecordLookAsync(int machineId, long revision, HttpsProxyAnswer answer, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NamesInAList : IAppAddressStore
    {
        private readonly List<AppAddress> _rows = [];

        public Task<AppAddress> FindAsync(int projectId, int environmentId, CancellationToken ct) => Task.FromResult(_rows.FirstOrDefault(r => r.ProjectId == projectId && r.EnvironmentId == environmentId));

        public Task<List<AppAddress>> FindOnServerAsync(int machineId, CancellationToken ct) => Task.FromResult(_rows.ToList());

        public Task<AppAddress> GiveAsync(AppAddress wanted, IReadOnlyList<string> hosts, CancellationToken ct)
        {
            (wanted.Host, wanted.State) = (hosts[0], AppHttpsStates.Waiting);
            _rows.Add(wanted);

            return Task.FromResult(wanted);
        }

        public Task RecordAsync(int machineId, string host, HttpsAppState state, CancellationToken ct)
        {
            var row = _rows.Single(r => r.Host == host);
            (row.State, row.ProblemCode) = (state.State, state.Code);

            return Task.CompletedTask;
        }

        public Task DropAsync(int projectId, int environmentId, CancellationToken ct) => Task.FromResult(_rows.RemoveAll(r => r.ProjectId == projectId && r.EnvironmentId == environmentId));

        public Task DropOnServerAsync(int machineId, string exceptUnder, CancellationToken ct) => throw new NotSupportedException();
    }
}
