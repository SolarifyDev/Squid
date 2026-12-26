using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Squid.Api.Controllers;
using Squid.Message.Models.Setup;
using Squid.LinuxTentacleE2ETests.Infrastructure;

namespace Squid.UnitTests.Services.Machines.Upgrade;

/// <summary>
/// install-tentacle.sh is fetched from GitHub main, so a host can be installed against a Squid server that predates the
/// helper layout (its upgrade script asks for <c>sudo systemd-run ...</c>, which the helper layout does not grant). The
/// installer therefore asks the server, anonymously, whether it advertises <see cref="ServerCapabilities.PrivilegeHelperUpgrade"/>
/// and writes the helper-only sudoers ONLY then; anything else (old server, no capability, unreachable, no --server) keeps the
/// layout installers wrote before, which the first upgrade by a capable server rewrites.
///
/// <para>The selection function is the installer's real text, run in bash with the real curl against an in-process HTTP server
/// whose "new" answer is the real <see cref="SetupStatusController"/> response serialised the way ASP.NET does.</para>
/// </summary>
public sealed class InstallTentaclePrivilegeLayoutSelectionTests
{
    private const string BeginMarker = "# -- Privilege layout selection";
    private const string EndMarker = "# -- end privilege layout selection";

    private static string RealNewServerAnswer()
    {
        var ok = (OkObjectResult)new SetupStatusController().GetStatus();

        return JsonSerializer.Serialize(ok.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    [Fact]
    public void CapabilityName_IsPinnedBetweenInstallerAndServer()
    {
        PrivilegeLayoutFiles.InstallScript.ShouldContain($"PRIVILEGE_CAPABILITY=\"{ServerCapabilities.PrivilegeHelperUpgrade}\"\n");
        ServerCapabilities.PrivilegeHelperUpgrade.ShouldBe("privilege-helper-upgrade", "renaming it strands every host installed against an already-deployed server on the legacy layout");
    }

    [Fact]
    public void RealServerAnswer_AdvertisesTheCapability_InTheFormTheInstallerGreps()
    {
        RealNewServerAnswer().ShouldContain($"\"{ServerCapabilities.PrivilegeHelperUpgrade}\"");
    }

    [Theory]
    [InlineData("new-server", "helper")]
    [InlineData("old-server-no-capabilities-field", "legacy")]
    [InlineData("other-capability-only", "legacy")]
    [InlineData("longer-capability-name", "legacy")]
    [InlineData("http-404", "legacy")]
    [InlineData("http-500", "legacy")]
    [InlineData("garbage-body", "legacy")]
    [InlineData("unreachable", "legacy")]
    [InlineData("no-server-given", "legacy")]
    public void Installer_PicksTheLayoutFromWhatTheServerReports(string scenario, string expectedLayout)
    {
        using var server = new FakeServer(scenario switch
        {
            "new-server" => (200, RealNewServerAnswer()),
            "old-server-no-capabilities-field" => (200, "{\"required\":false}"),
            "other-capability-only" => (200, "{\"required\":false,\"capabilities\":[\"something-else\"]}"),
            "longer-capability-name" => (200, "{\"capabilities\":[\"privilege-helper-upgrade-v2\"]}"),
            "http-404" => (404, "{\"capabilities\":[\"privilege-helper-upgrade\"]}"),
            "http-500" => (500, "{\"capabilities\":[\"privilege-helper-upgrade\"]}"),
            "garbage-body" => (200, "<html>privilege-helper-upgrade</html>"),
            _ => (200, "{}")
        });

        var url = scenario switch
        {
            "unreachable" => $"http://127.0.0.1:{FreePort()}",
            "no-server-given" => "",
            _ => server.Url
        };

        SelectLayout(url).ShouldBe(expectedLayout);
    }

    /// <summary>The helper layout's scope drops the groups with setpriv: a host without it must keep the legacy layout, which still upgrades.</summary>
    [Fact]
    public void Installer_WithoutSetpriv_KeepsTheLegacyLayout_EvenForACapableServer()
    {
        using var server = new FakeServer((200, RealNewServerAnswer()));

        SelectLayout(server.Url, setpriv: false).ShouldBe("legacy");
        server.Requests.ShouldBeEmpty("no point asking the server: the answer cannot change the outcome");
    }

    // ── --privilege-layout: the generating server states the layout, so the installer's HTTPS probe is not needed ────────

    /// <summary>RED before: the HTTPS probe fails silently against a self-signed certificate (unreachable here) and the host stays legacy.</summary>
    [Theory]
    [InlineData("unreachable")]
    [InlineData("no-server-given")]
    [InlineData("old-server")]
    public void Installer_ExplicitHelperLayout_IsUsedWithoutAskingTheServer(string server)
    {
        using var fake = new FakeServer((200, "{\"required\":false}"));
        var url = server switch { "unreachable" => $"http://127.0.0.1:{FreePort()}", "no-server-given" => "", _ => fake.Url };

        SelectLayout(url, explicitLayout: "helper").ShouldBe("helper");
        fake.Requests.ShouldBeEmpty("an explicit layout skips the probe");
    }

    [Fact]
    public void Installer_ExplicitLegacyLayout_IsHonoured_EvenForACapableServer()
    {
        using var server = new FakeServer((200, RealNewServerAnswer()));

        SelectLayout(server.Url, explicitLayout: "legacy").ShouldBe("legacy");
        server.Requests.ShouldBeEmpty();
    }

    /// <summary>Explicit does not override the setpriv requirement: a layout that cannot run is never written.</summary>
    [Fact]
    public void Installer_ExplicitHelperLayout_StillNeedsSetpriv()
    {
        SelectLayout("", setpriv: false, explicitLayout: "helper").ShouldBe("legacy");
    }

    [Theory]
    [InlineData("HELPER")]
    [InlineData("auto")]
    [InlineData("helper;id")]
    public void Installer_RejectsAnUnknownLayoutValue(string value)
    {
        var (exitCode, layout) = RunSelect("", true, value);

        exitCode.ShouldBe(1);
        layout.ShouldBe("", "the installer must stop before it writes anything");
    }

    [Fact]
    public void Installer_ParsesTheOption_AndAbsentStillMeansProbe()
    {
        PrivilegeLayoutFiles.InstallScript.ShouldContain("--privilege-layout) PRIVILEGE_LAYOUT_ARG=\"$2\"; shift 2 ;;");
        PrivilegeLayoutFiles.InstallScript.ShouldContain("PRIVILEGE_LAYOUT_ARG=\"\"\n");

        using var server = new FakeServer((200, RealNewServerAnswer()));

        SelectLayout(server.Url).ShouldBe("helper");
        server.Requests.ShouldBe(new[] { "/api/setup/status" });
    }

    [Fact]
    public void Installer_AsksTheAnonymousStatusRoute_WithoutCredentials()
    {
        using var server = new FakeServer((200, RealNewServerAnswer()));

        SelectLayout(server.Url).ShouldBe("helper");

        server.Requests.ShouldBe(new[] { "/api/setup/status" });
        server.AuthorizationHeaders.ShouldAllBe(h => string.IsNullOrEmpty(h), "the probe must work with no credentials");
    }

    [Fact]
    public void Installer_BothLayoutsAreWritten_LegacyBranchIsTheOldGrant_HelperBranchIsTheSsot()
    {
        var script = PrivilegeLayoutFiles.InstallScript;
        var helperIf = script.IndexOf("if [ \"$PRIVILEGE_LAYOUT\" = \"helper\" ]; then\n    rm -f \"$PACKAGE_INSTALL_HELPER\"\n    install_root_helper \"$UPGRADE_PRIV_HELPER\"", StringComparison.Ordinal);
        var legacyElse = script.IndexOf("    else\n    # LEGACY layout: byte-for-byte", StringComparison.Ordinal);
        var privHeredoc = script.IndexOf("<<'PRIV_EOF'", StringComparison.Ordinal);
        var coreHeredoc = script.IndexOf("<<SUDOERS_CORE_EOF", StringComparison.Ordinal);

        helperIf.ShouldBeGreaterThan(-1);
        legacyElse.ShouldBeGreaterThan(helperIf);
        privHeredoc.ShouldBeInRange(helperIf, legacyElse);
        coreHeredoc.ShouldBeGreaterThan(legacyElse, "the legacy grant is written only when the layout is legacy");

        var legacy = script[legacyElse..];
        legacy.ShouldContain("NOPASSWD: /bin/systemd-run --scope --collect --quiet *", customMessage: "the transitional grant is byte-for-byte the pre-helper one, so an older server keeps upgrading this host");
    }

    [Fact]
    public void Installer_RollbackDir_IsServiceOwnedOnlyOnTheLegacyLayout()
    {
        var script = PrivilegeLayoutFiles.InstallScript;
        var helperBranch = script.IndexOf("if [ \"$PRIVILEGE_LAYOUT\" = \"helper\" ]; then\n    # Auto-rollback snapshots", StringComparison.Ordinal);
        var mkdir = script.IndexOf("mkdir -p \"$STATE_DIR/rollback\"", StringComparison.Ordinal);
        var rm = script.IndexOf("rm -rf \"$STATE_DIR/rollback\"", StringComparison.Ordinal);

        helperBranch.ShouldBeGreaterThan(-1);
        rm.ShouldBeGreaterThan(helperBranch);
        mkdir.ShouldBeGreaterThan(rm, "mkdir (service-owned) is in the else branch after the helper-layout removal");
    }

    // ── harness ─────────────────────────────────────────────────────────────

    private const string HaveSetpriv = "have_setpriv() { command -v setpriv >/dev/null 2>&1; }";

    private static string SelectLayout(string serverUrl, bool setpriv = true, string explicitLayout = "")
    {
        var (_, layout) = RunSelect(serverUrl, setpriv, explicitLayout);

        return layout;
    }

    private static (int ExitCode, string Layout) RunSelect(string serverUrl, bool setpriv, string explicitLayout)
    {
        var script = PrivilegeLayoutFiles.InstallScript;
        var start = script.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = script.IndexOf(EndMarker, StringComparison.Ordinal);

        start.ShouldBeGreaterThan(-1);
        end.ShouldBeGreaterThan(start);

        var fragment = script[start..end];

        // Hermetic: whether the machine running the tests has setpriv must not decide the outcome.
        fragment.ShouldContain(HaveSetpriv);
        fragment = fragment.Replace(HaveSetpriv, setpriv ? "have_setpriv() { return 0; }" : "have_setpriv() { return 1; }", StringComparison.Ordinal);
        var psi = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"{fragment}\necho LAYOUT=$PRIVILEGE_LAYOUT");
        psi.Environment["SERVER_URL"] = serverUrl;
        psi.Environment["PRIVILEGE_LAYOUT_ARG"] = explicitLayout;

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        p.StandardError.ReadToEnd();
        p.WaitForExit(TimeSpan.FromSeconds(60)).ShouldBeTrue();

        var line = stdout.Result.Split('\n').LastOrDefault(l => l.StartsWith("LAYOUT=", StringComparison.Ordinal));

        return (p.ExitCode, line == null ? "" : line["LAYOUT=".Length..].Trim());
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();

        return port;
    }

    private sealed class FakeServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task _loop;

        public string Url { get; }
        public List<string> Requests { get; } = new();
        public List<string> AuthorizationHeaders { get; } = new();

        public FakeServer((int Status, string Body) answer)
        {
            _listener = LoopbackHttpListener.Start("127.0.0.1", out var port);
            Url = $"http://127.0.0.1:{port}";
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;

                    try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
                    catch { return; }

                    Requests.Add(ctx.Request.Url!.AbsolutePath);
                    AuthorizationHeaders.Add(ctx.Request.Headers["Authorization"]);
                    ctx.Response.StatusCode = answer.Status;
                    var bytes = Encoding.UTF8.GetBytes(answer.Body);
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                    ctx.Response.Close();
                }
            });
        }

        public void Dispose()
        {
            _listener.Close();
            try { _loop.Wait(2000); } catch { /* listener shutdown */ }
        }
    }
}
