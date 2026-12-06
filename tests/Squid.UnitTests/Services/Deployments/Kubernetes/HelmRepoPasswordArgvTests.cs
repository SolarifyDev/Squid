using System.Diagnostics;
using System.IO;
using System.Linq;
using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Kubernetes.Rendering;
using Squid.Core.Services.DeploymentExecution.Script.Files;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// S-11 (helm): the chart repository password must not be an argument of <c>helm repo add</c> (visible in ps and
/// /proc/pid/cmdline). Helm reads it from stdin with <c>--password-stdin</c>; a Helm too old to have that flag keeps
/// <c>--password</c>, so no running install stops working. The bash script runs under real bash with a stub helm that
/// records its arguments and its stdin.
/// </summary>
public class HelmRepoPasswordArgvTests
{
    private const string Password = "p@ss $w0rd\"x`y\\z-S11-LEAK";

    private static HelmUpgradeIntent Intent() => new()
    {
        Name = "helm-upgrade",
        ReleaseName = "myapp",
        ChartReference = "private/myapp",
        Repository = new HelmRepository { Name = "private", Url = "https://charts.example.com", Username = "ci", Password = Password }
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bash_RepoAdd_PasswordGoesThroughStdin_WhenHelmSupportsIt_ElseThroughTheFlagAsBefore(bool helmHasPasswordStdin)
    {
        if (OperatingSystem.IsWindows()) return;

        var dir = Directory.CreateTempSubdirectory("helm-repo-").FullName;

        try
        {
            var log = Path.Combine(dir, "log");
            File.WriteAllText(Path.Combine(dir, "helm"), StubHelm);
            File.SetUnixFileMode(Path.Combine(dir, "helm"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var script = Path.Combine(dir, "script.sh");
            File.WriteAllText(script, HelmUpgradeScriptBuilder.Build(Intent(), ScriptSyntax.Bash));

            var (exit, _) = await RunAsync(dir, script, log, helmHasPasswordStdin);

            exit.ShouldBe(0);
            var calls = File.ReadAllText(log);
            var repoAdd = calls.Split('\n').Single(l => l.StartsWith("ARGV helm repo add private"));

            if (helmHasPasswordStdin)
            {
                repoAdd.ShouldNotContain("S11-LEAK", customMessage: "the password must not be an argument of helm");
                repoAdd.ShouldContain("--password-stdin");
                calls.ShouldContain($"STDIN {Password}");
            }
            else
            {
                repoAdd.ShouldContain($"--password {Password}");
            }

            calls.Split('\n').Where(l => l.StartsWith("ARGV helm upgrade")).ShouldNotBeEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PowerShell_RepoAdd_PasswordGoesThroughStdin_WithTheFlagAsFallback()
    {
        var script = HelmUpgradeScriptBuilder.Build(Intent(), ScriptSyntax.PowerShell);

        script.ShouldContain("--password-stdin --force-update");
        script.ShouldContain("--password \"");
        script.ShouldContain("| & helm repo add");
        script.ShouldContain("-match '--password-stdin'");
    }

    private const string StubHelm = """
        #!/bin/bash
        echo "ARGV helm $*" >> "$STUB_LOG"
        if [ "$1 $2" = "repo add" ]; then
          if [ "$3" = "--help" ]; then
            if [ "$STUB_HAS_STDIN_FLAG" = "true" ]; then echo "      --password-stdin             read chart repository password from stdin"; fi
            exit 0
          fi
          case " $* " in *" --password-stdin "*) echo "STDIN $(cat)" >> "$STUB_LOG" ;; esac
        fi
        exit 0
        """;

    private static async Task<(int Exit, string Output)> RunAsync(string dir, string script, string log, bool helmHasPasswordStdin)
    {
        var start = new ProcessStartInfo("bash", script) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.Environment["PATH"] = $"{dir}:{Environment.GetEnvironmentVariable("PATH")}";
        start.Environment["STUB_LOG"] = log;
        start.Environment["STUB_HAS_STDIN_FLAG"] = helmHasPasswordStdin ? "true" : "false";

        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return (process.ExitCode, await output + await error);
    }
}
