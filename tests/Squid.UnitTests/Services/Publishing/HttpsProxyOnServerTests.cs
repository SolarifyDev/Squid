using System.Diagnostics;
using System.IO;
using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Publishing.Https;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Machines;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>What turning https on and off does on a server, and what Squid makes of the answer. The scripts run in a real bash, with a <c>docker</c> that answers from a folder; the real Docker has its own test.</summary>
public class HttpsProxyOnServerTests : IDisposable
{
    // container/, network/ and volume/ hold a file for each, with the installation and the number of the server it belongs to. "fail" names the command that fails, "says" what it says, "logs" what the web server says.
    private const string StubDocker = """
        #!/bin/bash
        cd "$(dirname "$0")"
        last="${!#}"
        echo "$*" >> calls
        if [ -s fail ] && [[ "$*" == $(cat fail)* ]]; then cat says >&2 2>/dev/null; if [ "$1 $2" = "run -d" ]; then echo me/41 > container/squid-proxy; fi; exit 1; fi
        case "$1 $2" in
          "ps -q") ;;
          "ps -a") ls container ;;
          "ps --filter") cat "holder-${3#publish=}" 2>/dev/null ;;
          "network ls") ls network ;;
          "volume ls") ls volume ;;
          "container inspect"|"volume inspect") cat "$1/$last" ;;
          "network inspect") case "$4" in *Containers*) cat members 2>/dev/null ;; *) cat "network/$last" ;; esac ;;
          "network create"|"volume create") echo "${4#squid.https=}" > "$1/$last" ;;
          "network disconnect") echo "left $last" >> events ;;
          "network rm") rm "network/$3" ;;
          "image inspect") [ -f has-image ] ;;
          "pull --quiet") touch has-image ;;
          "run --rm") case "$*" in *validate*) [ ! -f invalid ] ;; *) cat > "caddyfile-test"; rm -f domain ;; esac ;;
          "run -d") if [ "$last" = "$(cat refuses 2>/dev/null)" ]; then echo "exec format error" >&2; exit 1; fi; echo me/41 > container/squid-proxy; echo "$last" > image ;;
          "rm -f") rm "container/$3" ;;
          "exec squid-proxy") case "$3" in sh) [ -f certificate ] ;; cat) cat domain 2>/dev/null ;; *) echo reloaded ;; esac ;;
          "exec -i") case "$*" in *squid-domain*) cat > domain ;; *) cat > caddyfile-real ;; esac ;;
          "logs --tail") cat logs 2>/dev/null ;;
          "inspect --format") case "$3" in *Config.Image*) cat image ;; *Status*) if [ -f stopped ]; then echo exited; else echo running; fi ;; *) if [ -f stopped ]; then echo false; else echo true; fi ;; esac ;;
          *) echo "not expected: $*" >&2; exit 9 ;;
        esac
        """;

    private readonly string _server = Directory.CreateTempSubdirectory("https-proxy-").FullName;
    private readonly Mock<ITargetScriptRunner> _scripts = new();
    private readonly Machine _machine = new() { Id = 41, Name = "web-01" };
    private readonly Mock<TimeProvider> _time = new();
    private readonly HttpsProxySetting _setting = new() { CertificatePatience = TimeSpan.FromSeconds(1) };

    public HttpsProxyOnServerTests()
    {
        foreach (var kind in new[] { "container", "network", "volume" }) Directory.CreateDirectory(Path.Combine(_server, kind));

        Write("docker", StubDocker);
        Write("ss", "#!/bin/bash\ncat \"$(dirname \"$0\")/listening-${2##*:}\" 2>/dev/null\n");
        Write("certificate", "");

        if (!OperatingSystem.IsWindows()) foreach (var tool in new[] { "docker", "ss" }) File.SetUnixFileMode(Path.Combine(_server, tool), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).Returns<Machine, string, ScriptSyntax, CancellationToken>((_, script, _, _) => RunAsync(script));
    }

    public void Dispose() => Directory.Delete(_server, recursive: true);

    private void Write(string file, string content) => File.WriteAllText(Path.Combine(_server, file), content);

    private string Read(string file) => File.Exists(Path.Combine(_server, file)) ? File.ReadAllText(Path.Combine(_server, file)) : "";

    private bool IsThere(string file) => File.Exists(Path.Combine(_server, file));

    private HttpsProxyOnServer Server() => new(_scripts.Object, new ServiceMessageParser(), Mock.Of<IInstallation>(i => i.GetIdAsync(It.IsAny<CancellationToken>()) == Task.FromResult("me")), _setting, _time.Object);

    private Task<HttpsAppsAnswer> ApplyAsync() => Server().ApplyAppsAsync(_machine, new HttpsApps("apps.example.com", 1, [], null), CancellationToken.None);

    private static string B64(string text) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));

    private Task<HttpsProxyAnswer> TurnOnAsync() => Server().TurnOnAsync(_machine, "apps.example.com", CancellationToken.None);

    private Task<HttpsProxyAnswer> TurnOffAsync() => Server().TurnOffAsync(_machine, CancellationToken.None);

    private async Task<ScriptExecutionResult> RunAsync(string script)
    {
        // What listens on the machine of the test is not this server's.
        const string probe = "port_answers() { (exec 3<>\"/dev/tcp/127.0.0.1/$1\") >/dev/null 2>&1; }";
        if (script.Contains("CERTIFICATE_SECONDS=")) script.ShouldContain(probe);

        Write("script.sh", script.Replace(probe, $"port_answers() {{ [ -f \"{_server}/answers-$1\" ]; }}"));
        var info = new ProcessStartInfo("/bin/bash", [Path.Combine(_server, "script.sh")]) { RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["PATH"] = $"{_server}:/usr/bin:/bin";

        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        return new ScriptExecutionResult { Success = process.ExitCode == 0, ExitCode = process.ExitCode, LogLines = [.. output.Split('\n')], StderrLines = [.. (await errors).Split('\n')] };
    }

    [Fact]
    public async Task OfEachName_TheLastWordCounts_AndOnlyWhatIsKnownIsBelieved()
    {
        static string Line(string name, string state, string code = "") => $"##squid[httpsApp name=\"{B64(name)}\" state=\"{B64(state)}\" code=\"{B64(code)}\"]";

        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).ReturnsAsync(new ScriptExecutionResult { Success = true, LogLines = [Line("a", "waiting"), Line("a", "ready"), Line("b", "failed", "limit_reached"), Line("c", "failed", "nonsense"), Line("d", "nonsense"), Line("", "ready"), Line("e", "failed", "app_not_there"), $"##squid[httpsAnswer state=\"{B64("on")}\"]"] });

        var answer = await Server().ApplyAppsAsync(_machine, new HttpsApps("apps.example.com", 1, [], null), CancellationToken.None);

        answer.Server.ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.On));
        answer.Apps.OrderBy(a => a.Key).Select(a => (a.Key, a.Value.State, a.Value.Code)).ShouldBe([("a", "ready", null), ("b", "failed", "limit_reached"), ("c", "failed", "unknown"), ("e", "failed", "app_not_there")]);
    }

    // Of a certificate for 90 days, with 23 or 22 days left.
    [Theory]
    [InlineData(67, "ready", null)]
    [InlineData(68, "ready", "certificate_ending")]
    [InlineData(91, "ready", "certificate_ending")]
    [InlineData(68, "waiting", null)]       // it does not work yet, so there is nothing that ends
    public async Task ACertificateThatShouldHaveBeenRenewed_IsSaidOfItsApp_AndOfNoOther(int day, string state, string code)
    {
        var from = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var key = System.Security.Cryptography.ECDsa.Create();
        using var certificate = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=a", key, System.Security.Cryptography.HashAlgorithmName.SHA256).CreateSelfSigned(from, from.AddDays(90));
        _time.Setup(t => t.GetUtcNow()).Returns(from.AddDays(day));
        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).ReturnsAsync(new ScriptExecutionResult { Success = true, LogLines = [
            $"##squid[httpsCertificate name=\"{B64("a")}\" certificate=\"{B64(certificate.ExportCertificatePem())}\"]", $"##squid[httpsApp name=\"{B64("a")}\" state=\"{B64(state)}\"]",
            $"##squid[httpsCertificate name=\"{B64("b")}\" certificate=\"{B64("not one")}\"]", $"##squid[httpsApp name=\"{B64("b")}\" state=\"{B64("ready")}\"]", $"##squid[httpsAnswer state=\"{B64("on")}\"]"] });

        (await ApplyAsync()).Apps.OrderBy(a => a.Key).Select(a => a.Value).ShouldBe([new HttpsAppState(state, code), new HttpsAppState("ready")]);
    }

    [Theory]
    [InlineData("web_server_gone", null)]
    [InlineData("web_server_stopped", null, "stopped")]
    [InlineData("port_taken", "80", "stopped", "answers-80")]
    [InlineData("port_taken", "443 nginx", "stopped", "listening-443")]
    public async Task AWebServerThatIsNotThereAnyMore_IsSaidWithItsReason_AndNothingIsStarted(string code, string detail, params string[] files)
    {
        if (OperatingSystem.IsWindows()) return;

        await TurnOnAsync();
        (await ApplyAsync()).Server.ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.On) { Image = _setting.Image });
        if (files.Length == 0) File.Delete(Path.Combine(_server, "container/squid-proxy"));
        foreach (var file in files) Write(file, file.StartsWith("listening") ? "LISTEN 0 511 *:443 *:* users:((\"nginx\",pid=7,fd=6))" : "");
        Write("calls", "");

        (await ApplyAsync()).Server.ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Failed, code, detail));

        Read("calls").ShouldSatisfyAllConditions(c => c.ShouldNotContain("rm "), c => c.ShouldNotContain("run "), c => c.ShouldNotContain("start"), c => c.ShouldNotContain("exec"));
    }

    [Fact]
    public async Task ItComesOnline_AfterACertificateOfTheTestService_AndThenAsksOnlyTheRealOne()
    {
        if (OperatingSystem.IsWindows()) return;

        (await TurnOnAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.On));

        IsThere("container/squid-proxy").ShouldBeTrue();
        Read("caddyfile-test").ShouldSatisfyAllConditions(c => c.ShouldContain($"dir {_setting.TestAuthority}\n"), c => c.ShouldContain("squid-check.apps.example.com {"), c => c.ShouldNotContain(_setting.Authority));
        Read("caddyfile-real").ShouldSatisfyAllConditions(c => c.ShouldContain($"dir {_setting.Authority}\n"), c => c.ShouldNotContain("squid-check"), c => c.ShouldNotContain(_setting.TestAuthority), c => c.ShouldContain("import /etc/caddy/apps/*.caddy"));
        Read("calls").Split('\n').Single(l => l.StartsWith("run -d")).ShouldSatisfyAllConditions(
            c => c.ShouldContain("-p 80:80 -p 443:443"), c => c.ShouldContain("--restart unless-stopped"), c => c.ShouldContain("--memory 256m"), c => c.ShouldContain("--cap-drop ALL --cap-add NET_BIND_SERVICE --security-opt no-new-privileges"),
            c => c.ShouldContain("--log-driver json-file --log-opt max-size=10m --log-opt max-file=3"), c => c.ShouldNotContain("docker.sock"), c => c.ShouldNotContain("2019"));
    }

    [Theory]
    [InlineData("answers-80", "", "80", "80")]
    [InlineData("listening-443", "LISTEN 0 511 *:443 *:* users:((\"nginx\",pid=7,fd=6))", "443", "443 nginx")]
    [InlineData("answers-443", "", "443", "443 other_web")]
    public async Task APortSomebodyElseHas_ChangesNothing_AndIsSaidByName(string file, string content, string port, string detail)
    {
        if (OperatingSystem.IsWindows()) return;

        Write(file, content);
        if (detail.EndsWith("web")) Write($"holder-{port}", "other_web\n");

        (await TurnOnAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.PortTaken, detail));

        Read("calls").ShouldNotContain("run ");
        (Directory.GetFiles(Path.Combine(_server, "network")).Length, Directory.GetFiles(Path.Combine(_server, "volume")).Length).ShouldBe((0, 0));
    }

    [Theory]
    [InlineData("Bind for 0.0.0.0:80 failed: port is already allocated", "port_taken", "80")]
    [InlineData("failed to bind host port for 0.0.0.0:443:172.18.0.2:443/tcp: address already in use", "port_taken", "443")]
    [InlineData("listen tcp4 0.0.0.0:80: bind: address already in use", "port_taken", "80")]
    [InlineData("no space left on device", "unknown", null)]
    public async Task WhatDockerRefusesAtTheStart_IsRead_AndNothingStays(string says, string code, string detail)
    {
        if (OperatingSystem.IsWindows()) return;

        Write("fail", "run -d");
        Write("says", says + "\n");

        (await TurnOnAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Failed, code, detail));

        IsThere("container/squid-proxy").ShouldBeFalse("a container that could not start is still made");
    }

    [Theory]
    [InlineData("urn:ietf:params:acme:error:dns", "name_not_found", "squid-check.apps.example.com")]
    [InlineData("urn:ietf:params:acme:error:connection", "not_reachable", "squid-check.apps.example.com")]
    [InlineData("urn:ietf:params:acme:error:unauthorized", "not_reachable", "squid-check.apps.example.com")]
    [InlineData("urn:ietf:params:acme:error:caa", "not_allowed_by_domain", null)]
    [InlineData("urn:ietf:params:acme:error:rateLimited", "limit_reached", null)]
    [InlineData("nothing it knows", "no_certificate", null)]
    public async Task WithoutACertificate_ThePortsAreFreeAgain_AndTheReasonIsSaid(string logs, string code, string detail)
    {
        if (OperatingSystem.IsWindows()) return;

        File.Delete(Path.Combine(_server, "certificate"));
        Write("logs", $"##squid[httpsAnswer state=\"b24=\"]\n{{\"error\":\"{logs}: no\"}}\n");

        (await TurnOnAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Failed, code, detail), "and what the web server prints is no answer of the script");

        (IsThere("container/squid-proxy"), IsThere("caddyfile-real")).ShouldBe((false, false));
    }

    [Theory]
    [InlineData("container/squid-proxy", "container squid-proxy")]
    [InlineData("network/squid-proxy", "network squid-proxy")]
    [InlineData("volume/squid-proxy-config", "volume squid-proxy-config")]
    [InlineData("volume/squid-proxy-data", "volume squid-proxy-data")]
    public async Task WhatAnotherMadeUnderThatName_IsNeverTouched(string file, string detail)
    {
        if (OperatingSystem.IsWindows()) return;

        foreach (var owner in new[] { "me/42\n", "another/41\n", "\n" })
        {
            Write(file, owner);

            (await TurnOnAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.NotOurs, detail));
            (await TurnOffAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.NotOurs, detail));

            Read(file).ShouldBe(owner);
        }

        Read("calls").ShouldNotContain("rm ");
    }

    [Fact]
    public async Task EverythingInTheWay_IsNamedAtOnce()
    {
        if (OperatingSystem.IsWindows()) return;

        foreach (var file in new[] { "container/squid-proxy", "network/squid-proxy", "volume/squid-proxy-data" }) Write(file, "me/7\n");

        (await TurnOnAsync()).Detail.ShouldBe("container squid-proxy, network squid-proxy, volume squid-proxy-data");
    }

    // The test service would say no now, and that must not take https from the apps.
    [Fact]
    public async Task ASecondTime_NothingChanges()
    {
        if (OperatingSystem.IsWindows()) return;

        await TurnOnAsync();
        Write("calls", "");
        File.Delete(Path.Combine(_server, "certificate"));

        (await TurnOnAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.On));

        IsThere("container/squid-proxy").ShouldBeTrue();
        Read("calls").ShouldSatisfyAllConditions(c => c.ShouldNotContain("rm "), c => c.ShouldNotContain("run "), c => c.ShouldNotContain("-i"));
    }

    [Fact]
    public async Task ANewerWebServer_TakesOver_WithoutAnotherCheckOfTheNames()
    {
        if (OperatingSystem.IsWindows()) return;

        await TurnOnAsync();
        _setting.Image = "caddy:newer";
        Write("calls", "");
        File.Delete(Path.Combine(_server, "certificate"));      // the test service would say no

        (await TurnOnAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.On));

        Read("image").Trim().ShouldBe("caddy:newer");
        Read("domain").ShouldBe("apps.example.com");
        Read("calls").Split('\n').Where(c => c.StartsWith("rm -f") || c.StartsWith("run ") || c.StartsWith("volume rm") || c.StartsWith("network rm")).Select(c => c.Contains("validate") ? "check" : c.Split(' ')[0]).ShouldBe(["check", "rm", "run"], "looked at before the one that runs is touched");
        Write("certificate", "");
        (await ApplyAsync()).Server.Image.ShouldBe("caddy:newer");
    }

    [Theory]
    [InlineData("fail", "pull", "image_unavailable", "caddy:newer", false)]
    [InlineData("invalid", "", "web_server_not_renewed", null, false)]
    [InlineData("refuses", "caddy:newer", "web_server_not_renewed", null, true)]
    [InlineData("fail", "exec squid-proxy caddy", "web_server_not_renewed", null, true)]        // it starts and does not answer
    public async Task WhenTheNewerOneDoesNotWork_TheOneBeforeRunsOn(string file, string content, string code, string detail, bool replaced)
    {
        if (OperatingSystem.IsWindows()) return;

        await TurnOnAsync();
        var before = _setting.Image;
        _setting.Image = "caddy:newer";
        if (code == "image_unavailable") File.Delete(Path.Combine(_server, "has-image"));
        Write("calls", "");
        Write(file, content);

        (await TurnOnAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.On, code, detail));

        (IsThere("container/squid-proxy"), Read("image").Trim(), Read("domain")).ShouldBe((true, before, "apps.example.com"));
        Read("calls").Contains("rm -f squid-proxy").ShouldBe(replaced);
    }

    [Fact]
    public async Task WhenNeitherStarts_ItIsNotSaidToBeOn()
    {
        if (OperatingSystem.IsWindows()) return;

        await TurnOnAsync();
        _setting.Image = "caddy:newer";
        Write("fail", "run -d");

        (await TurnOnAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.WebServerGone));
    }

    [Theory]
    [InlineData("stopped", "")]
    [InlineData("domain", "other.example.com")]
    [InlineData("domain", "")]       // stopped before the end, so it still asks the test service
    public async Task WhatIsNotOnToTheEnd_StartsAnew_WithWhatIsThere(string file, string content)
    {
        if (OperatingSystem.IsWindows()) return;

        await TurnOnAsync();
        Write("calls", "");
        Write(file, content);

        await TurnOnAsync();

        Read("calls").ShouldSatisfyAllConditions(c => c.ShouldContain("rm -f squid-proxy"), c => c.ShouldContain("run -d"), c => c.ShouldNotContain(" create "), c => c.ShouldNotContain("pull"));
    }

    [Fact]
    public async Task GivingThePortsBack_LetsTheAppsGo_AndKeepsTheCertificates()
    {
        if (OperatingSystem.IsWindows()) return;

        await TurnOnAsync();
        Write("members", "squid-shop-p1-e1 squid-blog-p2-e1 ");
        Write("network/squid-proxy-2", "me/41\n");
        Write("container/squid-proxy-2", "me/41\n");

        (await TurnOffAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Off));

        (IsThere("container/squid-proxy"), IsThere("network/squid-proxy"), IsThere("volume/squid-proxy-data"), IsThere("volume/squid-proxy-config")).ShouldBe((false, false, true, true));
        (IsThere("container/squid-proxy-2"), IsThere("network/squid-proxy-2")).ShouldBe((true, true));
        Read("events").ShouldBe("left squid-shop-p1-e1\nleft squid-blog-p2-e1\n");
        (await TurnOffAsync()).State.ShouldBe(ServerHttpsStates.Off, "a second time there is nothing to do");
    }

    [Theory]
    [InlineData(true, "ps -q", "no_docker")]
    [InlineData(true, "ps -a", "unknown")]
    [InlineData(true, "volume ls", "unknown")]
    [InlineData(true, "pull", "image_unavailable")]
    [InlineData(true, "network create", "unknown")]
    [InlineData(true, "run --rm", "unknown")]
    [InlineData(true, "exec -i", "unknown")]
    [InlineData(true, "exec squid-proxy caddy", "unknown")]
    [InlineData(false, "ps -a", "unknown")]
    [InlineData(false, "rm -f", "unknown")]
    [InlineData(false, "network rm", "unknown")]
    [InlineData(false, "network inspect --format {{index", "unknown")]
    public async Task WhenDockerFails_ItIsNeverTakenForDone(bool on, string failing, string code)
    {
        if (OperatingSystem.IsWindows()) return;

        if (!on) await TurnOnAsync();
        Write("fail", failing);

        var answer = await (on ? TurnOnAsync() : TurnOffAsync());

        (answer.State, answer.Code).ShouldBe((ServerHttpsStates.Failed, code));
        if (on) IsThere("container/squid-proxy").ShouldBeFalse();
    }

    [Fact]
    public async Task AWebServerThatStops_IsNotOn()
    {
        if (OperatingSystem.IsWindows()) return;

        Write("stopped", "");

        (await TurnOnAsync()).Code.ShouldBe(ServerHttpsProblems.Unknown);
        IsThere("container/squid-proxy").ShouldBeFalse();
    }

    [Theory]
    [InlineData(true, "nothing for Squid")]
    [InlineData(false, "##squid[httpsAnswer state=\"b24=\"]")]                                  // "on", but the script failed
    [InlineData(true, "##squid[httpsAnswer state=\"b2Zm\"]")]                                   // "off" is no answer to turning it on
    [InlineData(true, "##squid[httpsAnswer state=\"ZmFpbGVk\" code=\"bmV3\"]")]                // a code it does not know
    public async Task AnythingButAClearAnswer_IsAFailure(bool success, string line)
    {
        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).ReturnsAsync(new ScriptExecutionResult { Success = success, LogLines = [line] });

        (await TurnOnAsync()).Code.ShouldBe(ServerHttpsProblems.ServerDidNotAnswer);
    }

    [Fact]
    public async Task AServerThatCannotBeReached_OrIsTooSlow_IsAFailure()
    {
        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("no route"));
        (await TurnOnAsync()).ShouldBe(new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.ServerDidNotAnswer, "no route"));

        _setting.Patience = TimeSpan.FromMilliseconds(20);
        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).Returns<Machine, string, ScriptSyntax, CancellationToken>(async (_, _, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; });
        (await TurnOnAsync()).Detail.ShouldBe("It may be busy with a deployment.");
    }

    [Fact]
    public async Task WhenSquidItselfStops_ItIsNoFailureOfTheServer()
    {
        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).Returns<Machine, string, ScriptSyntax, CancellationToken>((_, _, _, ct) => Task.FromCanceled<ScriptExecutionResult>(ct));

        await Should.ThrowAsync<OperationCanceledException>(() => Server().TurnOnAsync(_machine, "apps.example.com", new CancellationToken(true)));
    }

    [Fact]
    public void TheDomain_ReachesTheScriptOnlyAsBase64() => HttpsProxyOnServer.OnScript("me/41", "x'; rm -rf / #{A}", _setting).ShouldSatisfyAllConditions(s => s.ShouldNotContain("x'; rm"), s => s.ShouldNotContain("#{A}"));

    [Fact]
    public void TheDefaults()
    {
        var setting = new HttpsProxySetting();

        setting.Image.ShouldBe(StaticSiteRecipe.ServerImage, "a server fetches one image");
        setting.TestAuthority.ShouldContain("acme-staging-v02");
        setting.Authority.ShouldContain("acme-v02");
        setting.Patience.ShouldBeGreaterThan(setting.CertificatePatience * 5);
        setting.LostAfter.ShouldBeGreaterThan(setting.Patience, "a lost request and its script must not meet the next one");
    }
}
