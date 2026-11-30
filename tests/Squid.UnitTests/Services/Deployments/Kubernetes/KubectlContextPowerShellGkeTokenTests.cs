using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Models.Deployments.Execution;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// KubectlContext.ps1 executed under real pwsh with the stub kubectl / gcloud / gke-gcloud-auth-plugin / squid-calamari (see
/// <see cref="KubectlContextScriptHarness"/>): the PowerShell twin of the bash GKE wiring, across key kinds, locations,
/// squid-calamari shipped or not and the server tuning gcloud or not. Native cells are exactly those
/// <c>KubernetesApiCredentialPlugin.ForGoogle</c> picks squid-calamari for, as in <see cref="KubectlContextGkeModeMatrixTests"/>.
/// Runs wherever pwsh is on PATH (GitHub's Ubuntu runners have it; <see cref="KubectlContextPowerShellAksTokenTests"/> fails CI
/// if a runner lacks it).
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextPowerShellGkeTokenTests
{
    private static ScriptContext PowerShell(string mode)
    {
        var context = KubectlContextGcloudCliPathGoldenTests.Context(mode);
        context.Syntax = ScriptSyntax.PowerShell;

        return context;
    }

    public static IEnumerable<object[]> NativeCells() => new[] { "zone", "region", "both", "internal", "nogcloud", "noplugin" }.Select(m => new object[] { m });

    [Theory]
    [MemberData(nameof(NativeCells))]
    public async Task Native_AsksSquidCalamariForTheCluster_KeyOnlyInTheCredentialFile(string mode)
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = KubectlContextGcloudCliPathGoldenTests.Arrange(mode);
        var plugin = run.InstallStubCredentialPlugin();
        var location = mode is "region" or "both" ? "europe-west1" : "europe-west1-b";

        await run.RunPowerShellAsync(RenderGke(Template.Context, PowerShell(mode), "Write-Host \"CREDENTIAL-FILE=$($script:kubeCredentialFile)\"; Write-Host \"ENV=[$env:SQUID_KUBE_CREDENTIAL_FILE]\"", plugin, gcloudConnectionConfigured: false));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        var cluster = run.Calls.Single(c => c.StartsWith("squid-calamari kube-cluster "));
        cluster.ShouldStartWith($"squid-calamari kube-cluster --provider=gcp-gke --container-api=https://container.googleapis.com/ --project=proj --location={location} --cluster-name=gke{(mode == "internal" ? " --internal-ip" : "")} --kubeconfig=");
        cluster.ShouldEndWith($" --exec-command={plugin}");
        run.Calls.ShouldContain("squid-calamari-google-env SQUID_KUBE_CREDENTIAL_FILE=set GOOGLE_SERVICE_ACCOUNT_KEY=<unset>");
        run.Calls.ShouldContain("kubectl config set-context --current --namespace=default");
        run.Calls.ShouldNotContain(c => c.StartsWith("gcloud") || c.StartsWith("gke-gcloud-auth-plugin"));
        run.Stdout.ShouldContain($"  GKE token:   signed by Squid ({plugin} kube-credential)");

        var key = KubectlContextGcloudCliPathGoldenTests.Key(mode);
        KubectlContextGkeModeMatrixTests.CredentialFileCopy(run).ShouldBe(new Dictionary<string, string> { ["GOOGLE_SERVICE_ACCOUNT_KEY"] = key });
        run.Calls.ShouldNotContain(c => c.Contains(key) || c.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(key))) || c.Contains("NOT-A-REAL-KEY"));
        (run.Stdout + run.Stderr).ShouldNotContain("NOT-A-REAL-KEY");

        var credentialFile = run.Stdout.Split('\n').Single(l => l.StartsWith("CREDENTIAL-FILE="))["CREDENTIAL-FILE=".Length..].Trim();
        File.Exists(credentialFile).ShouldBeFalse("the script's finally block deletes the credential file");
        run.Stdout.ShouldContain("ENV=[]", Case.Sensitive, "the credential file is named to squid-calamari only, not to the user script's processes");
    }

    public static IEnumerable<object[]> CliCells() => new[]
    {
        new object[] { "zone", false, false },
        new object[] { "both", false, false },
        new object[] { "internal", false, false },
        new object[] { "zone", true, true },
        new object[] { "external", true, false },
        new object[] { "foreign-token-uri", true, false },
        new object[] { "universe", true, false }
    };

    [Theory]
    [MemberData(nameof(CliCells))]
    public async Task WhereSquidCalamariDoesNotSignIn_TheGcloudPathIsUnchanged(string mode, bool shipped, bool gcloudConfigured)
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = KubectlContextGcloudCliPathGoldenTests.Arrange(mode);
        var plugin = shipped ? run.InstallStubCredentialPlugin() : null;

        await run.RunPowerShellAsync(RenderGke(Template.Context, PowerShell(mode), "Write-Host done", plugin, gcloudConfigured));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.StartsWith("squid-calamari "));
        GcloudCalls(run).ShouldBe(ExpectedGcloudCalls(mode));
        run.Stdout.ShouldNotContain("GKE token:");
    }

    [Fact]
    public async Task DnsEndpointOnlyCluster_FallsBackToGcloud()
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = KubectlContextGcloudCliPathGoldenTests.Arrange("zone");
        var plugin = run.InstallStubCredentialPlugin();
        run.SetEnv("STUB_GKE_SIGN_IN", "dns-endpoint");

        await run.RunPowerShellAsync(RenderGke(Template.Context, PowerShell("zone"), "Write-Host \"CREDENTIAL-FILE=[$($script:kubeCredentialFile)]\"", plugin, gcloudConnectionConfigured: false));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("  GKE cluster 'gke' is reachable only through its DNS endpoint: using gcloud");
        run.Stdout.ShouldContain("CREDENTIAL-FILE=[]");
        GcloudCalls(run).ShouldBe(ExpectedGcloudCalls("zone"));
    }

    [Fact]
    public async Task SquidCalamariFails_TheScriptStops_WithItsDiagnosis()
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = KubectlContextGcloudCliPathGoldenTests.Arrange("zone");
        var plugin = run.InstallStubCredentialPlugin();
        run.SetEnv("STUB_KUBE_CLUSTER_ERROR", "DIAGNOSIS: Squid's gcp-gke plugin could not get the cluster's kubeconfig: the cause.");

        await run.RunPowerShellAsync(RenderGke(Template.Context, PowerShell("zone"), "Write-Host USER-SCRIPT-RAN", plugin, gcloudConnectionConfigured: false));

        run.ExitCode.ShouldBe(1);
        run.Stderr.ShouldContain("DIAGNOSIS: Squid's gcp-gke plugin could not get the cluster's kubeconfig: the cause.");
        run.Stdout.ShouldNotContain("USER-SCRIPT-RAN");
        run.Calls.ShouldNotContain(c => c.StartsWith("gcloud"));
    }

    [Fact]
    public async Task EmptyKey_WithSquidCalamari_KeepsTheGcloudPathsMessage()
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = KubectlContextGcloudCliPathGoldenTests.Arrange("emptykey");
        var plugin = run.InstallStubCredentialPlugin();

        await run.RunPowerShellAsync(RenderGke(Template.Context, PowerShell("emptykey"), "Write-Host done", plugin, gcloudConnectionConfigured: false));

        run.ExitCode.ShouldBe(1);
        run.Stderr.ShouldContain("ERROR: Cannot connect to Kubernetes target 'prod-eks': the JSON key of account 'ops' (id 5, GoogleCloudAccount) is empty. Edit the Google Cloud account and upload the service account JSON key.");
        run.Calls.ShouldNotContain(c => c.StartsWith("squid-calamari "));
    }

    private static string[] GcloudCalls(KubectlContextScriptHarness run) => run.Calls.Where(c => c.StartsWith("gcloud ")).Select(c => Regex.Replace(c, @"[^\s=]*gcp-key-[0-9a-f]+\.json", "<keyfile>")).ToArray();

    // The gcloud calls KubectlContext.ps1 has always made: --project before the location, and both --zone and --region
    // when both are set (bash keeps only the region).
    private static string[] ExpectedGcloudCalls(string mode)
    {
        var location = mode switch { "both" => " --zone=europe-west1-b --region=europe-west1", "region" => " --region=europe-west1", _ => " --zone=europe-west1-b" };

        return new[] { "gcloud auth activate-service-account --key-file=<keyfile>", $"gcloud container clusters get-credentials gke --project=proj{location}{(mode == "internal" ? " --internal-ip" : "")}" };
    }
}
