using System.IO;
using System.Linq;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Execution;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// The files the kubectl-context templates write secrets into (a token, a password, a client private key, cloud keys) are owner-only while they exist,
/// so no other local user can read them from the shared temp directory. KubectlContext.sh gets that from <c>umask 077</c>; KubectlContext.ps1 had no
/// umask and wrote them 0644 until every secret write went through <c>Write-OwnerOnlyFile</c>. The user script runs inside the context, after the
/// secret files are written and before the cleanup removes them, so it is where their modes are read.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextSecretFileModeTests
{
    private const int OwnerReadWrite = (int)(UnixFileMode.UserRead | UnixFileMode.UserWrite);

    private const string ListModes = "foreach ($f in Get-ChildItem -File -LiteralPath $env:TMPDIR) { Write-Output (\"MODE \" + $f.Name + \" \" + [int][System.IO.File]::GetUnixFileMode($f.FullName)) }";

    public static IEnumerable<object[]> SecretAccounts() => new[]
    {
        new object[] { AccountType.Token, new TokenCredentials { Token = "token-secret" }, "cred-token-" },
        new object[] { AccountType.UsernamePassword, new UsernamePasswordCredentials { Username = "u", Password = "password-secret" }, "cred-pass-" },
        new object[] { AccountType.ClientCertificate, new ClientCertificateCredentials { ClientCertificateData = "cert", ClientCertificateKeyData = "private-key" }, "client-key-" },
    };

    [Theory]
    [MemberData(nameof(SecretAccounts))]
    public async Task PowerShell_SecretFiles_AreOwnerOnly_WhileTheUserScriptRuns(AccountType accountType, object credentials, string secretFilePrefix)
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = new KubectlContextScriptHarness();
        var tmp = Directory.CreateDirectory(Path.Combine(run.WorkDirectory, "tmp")).FullName;
        var context = Context(accountType, credentials);

        context.Syntax = ScriptSyntax.PowerShell;
        run.SetEnv("TMPDIR", tmp + "/");

        await run.RunPowerShellAsync(Render(Template.Context, context, ListModes));

        run.ExitCode.ShouldBe(0, run.Diagnostics());

        var secretFiles = run.Stdout.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("MODE " + secretFilePrefix, StringComparison.Ordinal)).Select(l => l.Split(' ')).ToList();

        secretFiles.ShouldNotBeEmpty($"no {secretFilePrefix}* file was found while the user script ran, so this test proves nothing.\n{run.Diagnostics()}");
        secretFiles.ShouldAllBe(f => int.Parse(f[2]) == OwnerReadWrite, $"a secret file must be 0600 (owner read/write) while it exists.\n{run.Diagnostics()}");
    }

    // The bash template is owner-only through its umask; pinned so the two templates cannot drift apart again.
    [Fact]
    public async Task Bash_RunsUnderAnOwnerOnlyUmask()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();

        await run.RunAsync(Render(Template.Context, Context(AccountType.Token, new TokenCredentials { Token = "token-secret" }), "echo \"UMASK $(umask)\""));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("UMASK 0077");
    }
}
