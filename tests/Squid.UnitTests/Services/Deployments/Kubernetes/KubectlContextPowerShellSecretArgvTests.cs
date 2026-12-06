using System.IO;
using System.Linq;
using Squid.Message.Models.Deployments.Execution;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextSecretArgvTests;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// S-11 for KubectlContext.ps1, executed under real pwsh with real kubectl (only `kubectl config` runs; the stubs still log
/// every argument): the PowerShell twin of <see cref="KubectlContextSecretArgvTests"/>, over the same modes. For every mode:
/// no secret in any recorded argument; real `kubectl config view --raw` reads back exactly the secret and the user the old
/// argv flow wrote; the kubeconfig is owner-only with no placeholder left; the user script still runs. Runs wherever pwsh is
/// on PATH (the ubuntu-latest runner of the "Squid UnitTests" job in tests.yml); the first test fails on CI if pwsh is missing.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextPowerShellSecretArgvTests
{
    [Fact]
    public void OnGitHubActions_PowerShellIsOnPath_SoTheSecretArgvTestsNeverSkipSilently()
    {
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;

        FindPowerShell().ShouldNotBeNull("pwsh is not on PATH on this CI runner, so the KubectlContext.ps1 secret tests would skip; install PowerShell in the workflow");
    }

    // The bash cases, Context template only: KubectlContext.ps1 has no Setup twin.
    public static IEnumerable<object[]> Modes() => new[] { "token", "token-awkward", "token-control", "token-utf8", "basic", "aws-static", "aws-static+ep", "aws-role", "aws-role+ep" }.Select(m => new object[] { m });

    private const string UserScript = """
        Write-Host "KUBECONFIG-MODE=$([int][System.IO.File]::GetUnixFileMode($env:KUBECONFIG))"
        Write-Host "PLACEHOLDER-LEFT=$((Get-Content -Raw $env:KUBECONFIG).Contains('__SQUID_SECRET_'))"
        Write-Host "USER-SCRIPT-RAN"
        & kubectl config view --raw -o json
        """;

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task NoSecret_ReachesAnyArgument_AndTheKubeconfigStillCarriesIt(string mode)
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();
        var context = ContextFor(mode);
        context.Syntax = ScriptSyntax.PowerShell;

        await run.RunPowerShellAsync(Render(Template.Context, context, UserScript, credentialPlugin: null));

        run.ExitCode.ShouldBe(0, run.Diagnostics());

        // (d) the user script ran, and after the credentials were set up.
        run.Stdout.ShouldContain("USER-SCRIPT-RAN", Case.Sensitive, run.Diagnostics());

        // (a) no secret in any argument of any tool the script ran.
        foreach (var secret in SecretsOf(mode))
            run.Calls.Where(c => IsArgv(c) && c.Contains(secret)).ShouldBeEmpty($"{secret} must never be an argument of any process:\n{run.Diagnostics()}");

        // (b) real kubectl reads back exactly the secret, and the same user the old argv flow wrote.
        KubeconfigUser(run, Template.Context).ShouldBe(ExpectedUser(mode), run.Diagnostics());
        AssertSameUserAsTheOldArgvFlow(run, Template.Context, mode);
        AssertExternalIdsReachedTheAwsCliThroughItsInputFile(run, mode);

        // (c) owner-only, and the placeholder is gone.
        // 384 = 0600 (UserRead | UserWrite); printed as a number because pwsh versions order the flag names differently.
        run.Stdout.ShouldContain($"KUBECONFIG-MODE={(int)(UnixFileMode.UserRead | UnixFileMode.UserWrite)}", Case.Sensitive, run.Diagnostics());
        run.Stdout.ShouldContain("PLACEHOLDER-LEFT=False", Case.Sensitive, run.Diagnostics());
        Directory.GetFiles(Path.GetTempPath(), "aws-assume-*").ShouldBeEmpty("the AWS CLI input file holding the external id must be removed");
    }
}
