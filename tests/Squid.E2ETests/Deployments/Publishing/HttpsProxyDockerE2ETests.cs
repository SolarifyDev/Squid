using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Shouldly;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Publishing.Https;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Machines;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// Fidelity tier: HIGH. The real scripts run in a real bash against the real Docker of this machine, with the real Caddy on the real ports 80 and 443. The certificate service is Pebble, which
/// Let's Encrypt makes to test clients: it speaks the same protocol and really comes back in through the ports of this machine. Only two things are not Let's Encrypt: the image
/// trusts the certificate Pebble itself answers with, and the names are in Pebble's hosts file, not in a DNS.
/// The ports and names are fixed, so there is one test class and its tests run one after another. A machine that already has a <c>squid-proxy</c> of somebody else is left alone: the scripts refuse.
/// </summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public sealed partial class HttpsProxyDockerE2ETests : PublishRecipeDockerTest, IDisposable
{
    public const string PebbleImage = "ghcr.io/letsencrypt/pebble:2.10.3";

    private const string Domain = "apps.squid.test";
    private const string CheckHost = $"squid-check.{Domain}";
    private const string AppHost = $"shop.{Domain}";

    private const string PebbleConfig = """
        { "pebble": { "listenAddress": "0.0.0.0:14000", "managementListenAddress": "0.0.0.0:15000", "certificate": "/test/certs/localhost/cert.pem", "privateKey": "/test/certs/localhost/key.pem",
          "httpPort": 80, "tlsPort": 443, "ocspResponderURL": "", "externalAccountBindingRequired": false, "retryAfter": { "authz": 1, "order": 1 }, "keyAlgorithm": "ecdsa",
          "profiles": { "default": { "description": "for the test", "validityPeriod": 7776000 } } } }
        """;

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(60);

    private readonly string _id = Guid.NewGuid().ToString("N")[..12];
    private readonly string _root = Directory.CreateTempSubdirectory("squid-e2e-https-").FullName;
    private readonly Machine _machine = new() { Id = 1_000_000 + Random.Shared.Next(1_000_000), Name = "this machine" };
    private readonly HttpsProxySetting _setting;
    private readonly LocalServer _server = new();
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public HttpsProxyDockerE2ETests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;

        const string directory = "https://pebble:14000/dir";

        _setting = new HttpsProxySetting { Image = $"squid-e2e-https:{_id}", Authority = directory, TestAuthority = directory, CertificatePatience = TimeSpan.FromSeconds(40) };
    }

    private string Pebble => $"squid-e2e-pebble-{_id}";

    private string BrokenImage => $"squid-e2e-https:{_id}-broken";

    private string Blocker => $"squid-e2e-blocker-{_id}";

    private HttpsProxyOnServer Proxy => new(_server, new ServiceMessageParser(), new ThisInstallation(), _setting);

    private Task<HttpsProxyAnswer> TurnOnAsync() => Proxy.TurnOnAsync(_machine, Domain, CancellationToken.None);

    private Task<HttpsProxyAnswer> TurnOffAsync() => Proxy.TurnOffAsync(_machine, CancellationToken.None);

    public void Dispose()
    {
        if (DockerHost.IsUsable())
        {
            Docker("rm", "-f", Pebble);
            Docker("rm", "-f", Blocker);
            Proxy.TurnOffAsync(_machine, CancellationToken.None).GetAwaiter().GetResult();

            foreach (var volume in new[] { "squid-proxy-config", "squid-proxy-data" })
                if (Owner("volume", volume) == $"e2e/{_machine.Id}") Docker("volume", "rm", volume);

            Docker("image", "rm", "-f", $"squid-e2e-https:{_id}", BrokenImage);
        }

        Directory.Delete(_root, recursive: true);
    }

    private static ScriptRun Docker(params string[] arguments) => Run("docker", arguments, null, Short);

    private static void DockerWorks(params string[] arguments)
    {
        var run = Docker(arguments);

        run.ExitCode.ShouldBe(0, run.Describe($"docker {string.Join(' ', arguments)}"));
    }

    private static string Owner(string kind, string name)
    {
        var run = Docker(kind, "inspect", "--format", "{{index .Labels \"squid.https\"}}", name);

        return run.ExitCode == 0 ? run.Output.Trim() : null;
    }

    private static bool IsThere(string kind, string name) => Docker(kind, "inspect", name).ExitCode == 0;

    // Caddy that trusts Pebble, and Pebble in the network the script would make itself.
    private void StartPebble(params string[] hosts)
    {
        File.WriteAllText(Path.Combine(_root, "Dockerfile"), $"FROM {new HttpsProxySetting().Image}\nCOPY --from={PebbleImage} /test/certs/pebble.minica.pem /pebble.pem\nRUN cat /pebble.pem >> /etc/ssl/certs/ca-certificates.crt\n");
        File.WriteAllText(Path.Combine(_root, "pebble.json"), PebbleConfig);

        var build = Run("docker", ["build", "-t", _setting.Image, _root], null, TimeSpan.FromMinutes(3));
        build.ExitCode.ShouldBe(0, build.Describe("the web server that trusts Pebble was not built"));

        DockerWorks("network", "create", "--label", $"squid.https=e2e/{_machine.Id}", "squid-proxy");
        DockerWorks(["run", "-d", "--name", Pebble, "--network", "squid-proxy", "--network-alias", "pebble", "-e", "PEBBLE_VA_NOSLEEP=1", "-e", "PEBBLE_WFE_NONCEREJECT=0", .. hosts.SelectMany(h => new[] { "--add-host", h }), "-v", $"{_root}/pebble.json:/pebble.json:ro", PebbleImage, "-config", "/pebble.json"]);
    }

    private string Everything(HttpsProxyAnswer answer) => $"{answer}\n{_server.LastOutput}\n--- pebble ---\n{Docker("logs", "--tail", "60", Pebble).Output}";

    [Fact]
    public async Task AnAppGetsHttps_AndThePortsAreGivenBack()
    {
        if (!DockerHost.IsUsable()) return;

        StartPebble($"{CheckHost}:host-gateway", $"{AppHost}:host-gateway");

        var on = await TurnOnAsync();
        on.ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.On), Everything(on));
        Docker("exec", "squid-proxy", "sh", "-c", "ls -d /data/caddy/certificates/*/squid-check*").ExitCode.ShouldNotBe(0, "the certificate of the check is of no use later");

        DockerWorks("exec", "squid-proxy", "sh", "-c", $"printf '{AppHost} {{\\n\\trespond \"the shop\"\\n}}\\n' > /etc/caddy/apps/shop.caddy && caddy reload --config /etc/caddy/Caddyfile");
        (await AnswerOfAsync(AppHost)).ShouldBe("the shop");

        // On while it is on, and the certificate service is away: nothing changes.
        var container = Docker("inspect", "--format", "{{.Id}}", "squid-proxy").Output;
        DockerWorks("stop", Pebble);
        var still = await TurnOnAsync();
        still.ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.On), Everything(still));
        Docker("inspect", "--format", "{{.Id}}", "squid-proxy").Output.ShouldBe(container);
        (await AnswerOfAsync(AppHost)).ShouldBe("the shop");
        DockerWorks("start", Pebble);

        // Again, after somebody removed the container: the app's address is still there.
        DockerWorks("rm", "-f", "squid-proxy");
        var again = await TurnOnAsync();
        again.ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.On), Everything(again));
        (await AnswerOfAsync(AppHost)).ShouldBe("the shop");

        var off = await TurnOffAsync();
        off.ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Off), Everything(off));

        (IsThere("container", "squid-proxy"), IsThere("network", "squid-proxy")).ShouldBe((false, false));
        IsThere("container", Pebble).ShouldBeTrue("what was in the network goes on without it");
        Owner("volume", "squid-proxy-data").ShouldBe($"e2e/{_machine.Id}", "the certificates stay: a service gives only so many a week");
        IsFree(80).ShouldBeTrue();
        IsFree(443).ShouldBeTrue();
    }

    [Theory]
    [InlineData(null, ServerHttpsProblems.NameNotFound)]
    [InlineData($"{CheckHost}:127.0.0.1", ServerHttpsProblems.NotReachable)]        // leads to a machine where nothing listens
    public async Task WhenNamesDoNotLeadHere_ItSaysSo_AndHoldsNoPort(string host, string code)
    {
        if (!DockerHost.IsUsable()) return;

        StartPebble(host == null ? [] : [host]);

        var answer = await TurnOnAsync();

        answer.ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Failed, code, CheckHost), Everything(answer));
        IsThere("container", "squid-proxy").ShouldBeFalse();
        IsFree(443).ShouldBeTrue();
    }

    [Fact]
    public async Task APortOfSomebodyElse_IsNamed_AndTheirContainerRunsOn()
    {
        if (!DockerHost.IsUsable()) return;

        StartPebble();
        DockerWorks("run", "-d", "--name", Blocker, "-p", "80:8080", BuiltImage, "sleep", "600");

        var answer = await TurnOnAsync();

        answer.ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.PortTaken, $"80 {Blocker}"), Everything(answer));
        Docker("inspect", "--format", "{{.State.Running}}", Blocker).Output.Trim().ShouldBe("true");
        (IsThere("container", "squid-proxy"), IsThere("volume", "squid-proxy-data")).ShouldBe((false, false));
    }

    [Fact]
    public async Task ANetworkOfSomebodyElse_IsNeitherUsedNorRemoved()
    {
        if (!DockerHost.IsUsable()) return;

        StartPebble();
        var other = new Machine { Id = _machine.Id + 1, Name = "another server" };

        (await Proxy.TurnOnAsync(other, Domain, CancellationToken.None)).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.NotOurs, "network squid-proxy"));
        (await Proxy.TurnOffAsync(other, CancellationToken.None)).Code.ShouldBe(ServerHttpsProblems.NotOurs);

        Owner("network", "squid-proxy").ShouldBe($"e2e/{_machine.Id}");
    }

    // The certificate is Pebble's, which nobody trusts; that one was issued for this very name is what the handshake shows.
    private static async Task<string> AnswerOfAsync(string host, int port = 443, string issuer = "Pebble")
    {
        using var client = Visitor(host, port, issuer, TimeSpan.FromSeconds(5));
        var deadline = DateTime.UtcNow + Short;

        while (true)
        {
            try
            {
                return await client.GetStringAsync($"https://{host}/");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"https://{host} did not answer within {Short}: {ex}\n{Docker("logs", "--tail", "60", "squid-proxy").Output}");

                await Task.Delay(500);
            }
        }
    }

    private static HttpClient Visitor(string host, int port, string issuer, TimeSpan patience)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is System.Security.Cryptography.X509Certificates.X509Certificate2 c && c.MatchesHostname(host) && c.Issuer.Contains(issuer);
        handler.ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        };

        return new HttpClient(handler) { Timeout = patience };
    }

    private static bool IsFree(int port)
    {
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);

        try
        {
            socket.Connect(IPAddress.Loopback, port);

            return false;
        }
        catch (SocketException)
        {
            return true;
        }
    }

    private sealed class ThisInstallation : IInstallation
    {
        public Task<string> GetIdAsync(CancellationToken ct) => Task.FromResult("e2e");
    }

    /// <summary>The target's side of a script, without the Tentacle.</summary>
    private sealed class LocalServer : ITargetScriptRunner
    {
        public string LastOutput { get; private set; }

        public Task<ScriptExecutionResult> RunAsync(Machine machine, string script, ScriptSyntax syntax, CancellationToken ct)
        {
            var file = Path.Combine(Path.GetTempPath(), $"squid-e2e-https-{Guid.NewGuid():N}.sh");
            File.WriteAllText(file, script);

            try
            {
                var run = Run("/bin/bash", [file], null, TimeSpan.FromMinutes(3));
                LastOutput = run.Output;

                return Task.FromResult(new ScriptExecutionResult { Success = run.ExitCode == 0, ExitCode = run.ExitCode, LogLines = [.. run.Output.Split('\n').Select(l => l.TrimEnd('\r'))] });
            }
            finally
            {
                File.Delete(file);
            }
        }
    }
}
