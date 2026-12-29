using System.Net.Http;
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

    private readonly NamesInAList _names = new();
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
        _names.Packages[app.ProjectId] = app.PackageId;

        await new AppAddresses(new OnServer(Domain), _names, Proxy).DeployedAsync(project, new Environment { Id = app.EnvironmentId, Name = "Production" }, servers.Length == 0 ? [_machine] : servers, CancellationToken.None);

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

    [Theory]
    [InlineData("other.example.com", "app-p1-e1 squid-x-p1-e1 shop.other.example.com")]             // not the domain of this server
    [InlineData(Domain, "app-p1-e1 squid-x-p1-e1 shop.example.com")]
    [InlineData(Domain, "app-p1-e1 squid-x-p1-e1 a.b." + Domain)]
    [InlineData(Domain, "app-p1-e1 squid-x-p1-e1 shop{." + Domain)]
    public async Task ANameThatIsNotRight_ChangesNothing(string domain, string app)
    {
        if (!DockerHost.IsUsable()) return;

        StartWebServer();
        var words = app.Split(' ');

        var answer = await Proxy.ApplyAppsAsync(_machine, new HttpsApps(domain, [new HttpsApp(words[0], words[1], words[2])], null), CancellationToken.None);

        answer.Server.State.ShouldBe(ServerHttpsStates.Failed, _server.LastOutput);
        Docker("exec", "squid-proxy", "ls", "/etc/caddy/apps").Output.Trim().ShouldBeEmpty();
    }

    private sealed class OnServer(string domain) : IServerHttpsStore
    {
        public Task<ServerHttps> FindAsync(int machineId, CancellationToken ct) => Task.FromResult(new ServerHttps { MachineId = machineId, BaseDomain = domain, State = ServerHttpsStates.On });

        public Task<int?> BeginAsync(ServerHttps wanted, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> EndAsync(int machineId, int attempt, HttpsProxyAnswer answer, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class NamesInAList : IAppAddressStore
    {
        private readonly List<AppAddress> _rows = [];

        public Dictionary<int, string> Packages { get; } = new();

        public Task<AppAddress> FindAsync(int projectId, int environmentId, CancellationToken ct) => Task.FromResult(_rows.FirstOrDefault(r => r.ProjectId == projectId && r.EnvironmentId == environmentId));

        public Task<List<(AppAddress Address, string PackageId)>> FindOnServerAsync(int machineId, CancellationToken ct) => Task.FromResult(_rows.Select(r => (r, Packages[r.ProjectId])).ToList());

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
