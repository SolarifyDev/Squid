using System.Diagnostics;
using System.IO;
using System.Linq;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// Every rendered kubectl-context script parses, whatever is empty: each account type (with no credentials, so every
/// account placeholder renders empty) and the Pod Service Account, every endpoint provider, a known, an unknown and no Azure cloud, squid-calamari
/// shipped or not. A placeholder that renders empty inside nested quotes breaks the whole script for every target,
/// not just the one feature it belongs to. PowerShell is parsed by pwsh's own parser (GitHub's Ubuntu runners have it).
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextTemplateSyntaxTests
{
    private static readonly string[] Clouds = { "AzureCloud", "AzureGermanCloud", "" };

    public static IEnumerable<object[]> Cases() =>
        from account in Enum.GetValues<AccountType>().Select(a => (AccountType?)a).Append(null)
        from provider in Enum.GetValues<KubernetesApiEndpointProviderType>()
        select new object[] { account?.ToString() ?? "pod-service-account", provider };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task RenderedScripts_Parse_ForEveryCloudAndPluginChoice(string account, KubernetesApiEndpointProviderType provider)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        var plugin = run.InstallStubCredentialPlugin();

        foreach (var cloud in Clouds)
        foreach (var shipped in new[] { plugin, null })
        {
            await AssertBashParsesAsync(Render(Template.Context, Context(account, provider, ScriptSyntax.Bash), "true", shipped, cloud), $"{account}/{provider}/{cloud}/{shipped != null} Context.sh");
            await AssertBashParsesAsync(Render(Template.Setup, Context(account, provider, ScriptSyntax.Bash), credentialPlugin: shipped, azureCloud: cloud), $"{account}/{provider}/{cloud}/{shipped != null} Setup.sh");

            if (FindPowerShell() != null) await AssertPowerShellParsesAsync(Render(Template.Context, Context(account, provider, ScriptSyntax.PowerShell), "Write-Host done", shipped, cloud), $"{account}/{provider}/{cloud}/{shipped != null} Context.ps1");
        }
    }

    private static ScriptContext Context(string account, KubernetesApiEndpointProviderType provider, ScriptSyntax syntax)
    {
        var podServiceAccount = account == "pod-service-account";
        var context = KubectlContextScriptHarness.Context(podServiceAccount ? null : Enum.Parse<AccountType>(account), null, Endpoint(providerType: provider, usePodServiceAccount: podServiceAccount));
        context.Syntax = syntax;

        return context;
    }

    private static async Task AssertBashParsesAsync(string script, string label)
    {
        var (exit, output) = await ParseAsync("bash", script, ".sh", path => new[] { "-n", path });

        exit.ShouldBe(0, $"{label} does not parse:\n{output}");
    }

    private static async Task AssertPowerShellParsesAsync(string script, string label)
    {
        // The path is a GUID-named temp file (no quote in it), so it is safe inside single quotes.
        static string Parse(string path) => $"$errors = $null; [void][System.Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$errors); if ($errors) {{ $errors | ForEach-Object {{ \"$($_.Extent.StartLineNumber): $($_.Message)\" }}; exit 1 }}";

        var (exit, output) = await ParseAsync(FindPowerShell(), script, ".ps1", path => new[] { "-NoProfile", "-NonInteractive", "-Command", Parse(path) });

        exit.ShouldBe(0, $"{label} does not parse:\n{output}");
    }

    private static async Task<(int Exit, string Output)> ParseAsync(string shell, string script, string extension, Func<string, string[]> arguments)
    {
        var path = Path.Combine(Path.GetTempPath(), $"squid-kctx-parse-{Guid.NewGuid():N}{extension}");
        await File.WriteAllTextAsync(path, script);

        try
        {
            var startInfo = new ProcessStartInfo(shell) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in arguments(path)) startInfo.ArgumentList.Add(argument);

            using var process = System.Diagnostics.Process.Start(startInfo)!;
            var output = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));

            return (process.ExitCode, output);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
