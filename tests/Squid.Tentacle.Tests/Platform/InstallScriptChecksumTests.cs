using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Squid.Tentacle.Tests.Platform;

/// <summary>
/// install-tentacle.sh's tarball fallback verifies the published &lt;archive&gt;.sha256 exactly like the tarball upgrade and the root upgrade
/// helper: a valid published checksum MUST match (mismatch aborts, exit 7, before anything is extracted or installed); a missing or malformed
/// one is accepted with a warning so an install that works today keeps working. Real bash + real curl + a real local HTTP server; the
/// function under test is cut verbatim out of the production script. Skipped where bash/curl/sha256sum are absent.
/// </summary>
public sealed class InstallScriptChecksumTests : IDisposable
{
    private const string AfterVerify = "REACHED_EXTRACT";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "squid-installsum-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _archive = Encoding.UTF8.GetBytes("pretend tarball bytes " + Guid.NewGuid());

    public InstallScriptChecksumTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static bool ToolsAvailable => !OperatingSystem.IsWindows() && Which("bash") && Which("curl") && Which("sha256sum");

    private static bool Which(string tool)
    {
        foreach (var p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
            if (File.Exists(Path.Combine(p, tool))) return true;

        return false;
    }

    private static string ScriptPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "deploy", "scripts", "install-tentacle.sh");

            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException("deploy/scripts/install-tentacle.sh not found above the test binary");
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string ExtractFunction()
    {
        var script = File.ReadAllText(ScriptPath());
        var match = Regex.Match(script, @"^verify_archive_checksum\(\) \{.*?^\}", RegexOptions.Multiline | RegexOptions.Singleline);

        match.Success.ShouldBeTrue("verify_archive_checksum() not found in install-tentacle.sh");

        return match.Value;
    }

    /// <summary>Serves /a.tar.gz.sha256 with the given body/status; returns the base URL.</summary>
    private static (HttpListener Listener, string BaseUrl) Serve(HttpStatusCode status, string body)
    {
        var port = FreePort();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var ctx = await listener.GetContextAsync();
                    var bytes = Encoding.UTF8.GetBytes(body);
                    ctx.Response.StatusCode = (int)status;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
                catch { return; }
            }
        });

        return (listener, $"http://127.0.0.1:{port}");
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();

        return port;
    }

    private (int ExitCode, string Output) Run(HttpStatusCode status, string sha256Body)
    {
        var archivePath = Path.Combine(_dir, "tentacle.tar.gz");
        File.WriteAllBytes(archivePath, _archive);

        var (listener, baseUrl) = Serve(status, sha256Body);

        try
        {
            var script = $"set -euo pipefail\nARCHIVE_PATH='{archivePath}'\n{ExtractFunction()}\nverify_archive_checksum '{baseUrl}/a.tar.gz'\necho {AfterVerify}\n";
            var psi = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(script);
            psi.Environment["http_proxy"] = "";
            psi.Environment["https_proxy"] = "";
            psi.Environment["HTTP_PROXY"] = "";
            psi.Environment["HTTPS_PROXY"] = "";
            psi.Environment["NO_PROXY"] = "127.0.0.1";

            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            proc.WaitForExit(30000).ShouldBeTrue("bash did not finish");

            return (proc.ExitCode, stdout.Result + stderr.Result);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MatchingChecksum_Proceeds(bool uppercaseHex)
    {
        if (!ToolsAvailable) return;

        var hex = uppercaseHex ? Sha(_archive).ToUpperInvariant() : Sha(_archive);

        var (code, output) = Run(HttpStatusCode.OK, $"{hex}  squid-tentacle-linux-x64.tar.gz\n");

        code.ShouldBe(0, output);
        output.ShouldContain("SHA256 verified");
        output.ShouldContain(AfterVerify);
    }

    [Fact]
    public void MismatchingChecksum_ExitsSeven_AndNeverReachesExtract()
    {
        if (!ToolsAvailable) return;

        var wrong = new string('a', 64);

        var (code, output) = Run(HttpStatusCode.OK, $"{wrong}  x.tar.gz\n");

        code.ShouldBe(7, output);
        output.ShouldContain("SHA256 mismatch");
        output.ShouldContain("Nothing was installed");
        output.ShouldNotContain(AfterVerify);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "Not Found")]
    [InlineData(HttpStatusCode.OK, "<html>a mirror's soft-404 page</html>")]
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.OK, "abc123")]
    public void MissingOrMalformedChecksum_WarnsAndProceeds_SameAsTodaysUpgrade(HttpStatusCode status, string body)
    {
        if (!ToolsAvailable) return;

        var (code, output) = Run(status, body);

        code.ShouldBe(0, output);
        output.ShouldContain("no valid");
        output.ShouldContain("accepting the download unverified");
        output.ShouldContain(AfterVerify);
    }

    // Seam: the function proves nothing unless every download branch calls it, with the URL it actually downloaded, before extracting.
    [Fact]
    public void EveryDownloadBranch_VerifiesItsOwnUrl_BeforeExtraction()
    {
        var script = File.ReadAllText(ScriptPath());
        var extract = script.IndexOf("tar xzf \"$ARCHIVE_PATH\"", StringComparison.Ordinal);

        extract.ShouldBeGreaterThan(0);

        foreach (var call in new[] { "verify_archive_checksum \"$URL\"", "verify_archive_checksum \"$URL_PLAIN\"", "verify_archive_checksum \"$URL_V_PREFIXED\"" })
        {
            var at = script.IndexOf(call, StringComparison.Ordinal);

            at.ShouldBeGreaterThan(0, $"missing call: {call}");
            at.ShouldBeLessThan(extract, $"{call} must run before the archive is extracted");
        }

        Regex.Matches(script, @"^\s+verify_archive_checksum ""\$URL", RegexOptions.Multiline).Count.ShouldBe(3);
    }
}
