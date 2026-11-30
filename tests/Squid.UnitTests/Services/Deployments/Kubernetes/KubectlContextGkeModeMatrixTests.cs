using System.IO;
using System.Linq;
using System.Text;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// One run per cell of the GKE matrix, for the bash templates: Google Cloud mode (key kind — a Google service account key,
/// workload identity federation, a token endpoint outside Google, another universe, an empty key — × zonal / regional /
/// both / internal IP × gcloud or its auth plugin missing) × squid-calamari shipped or not × the server's environment
/// tuning gcloud's connection or not × Context / Setup template. Where squid-calamari signs in, the script asks it for the
/// cluster with exactly the target's project, location and endpoint choice and the key only in the credential file;
/// everywhere else the run is byte-for-byte the gcloud path of GcloudCliPath.golden.txt (captured before native GKE). The
/// plugin is the harness stub; the native binary's own behaviour is covered end to end in <see cref="KubectlContextNativeGkeTokenTests"/>.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextGkeModeMatrixTests
{
    public static IEnumerable<object[]> Cells() =>
        from mode in KubectlContextGcloudCliPathGoldenTests.Modes
        from shipped in new[] { true, false }
        from gcloudConfigured in new[] { false, true }
        from template in new[] { Template.Context, Template.Setup }
        select new object[] { mode, shipped, gcloudConfigured, template };

    [Theory]
    [MemberData(nameof(Cells))]
    public async Task EveryGkeMode_SignsInNatively_OnlyWhereSquidCalamariCan_ElseRunsExactlyAsBefore(string mode, bool shipped, bool gcloudConfigured, Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = KubectlContextGcloudCliPathGoldenTests.Arrange(mode);
        var plugin = shipped ? run.InstallStubCredentialPlugin() : null;

        await run.RunAsync(RenderGke(template, KubectlContextGcloudCliPathGoldenTests.Context(mode), "kubectl get --raw /api", plugin, gcloudConfigured));

        if (shipped && !gcloudConfigured && KubectlContextGcloudCliPathGoldenTests.NativeModes.Contains(mode))
        {
            AssertNative(run, mode, plugin, template);
            return;
        }

        KubectlContextGcloudCliPathGoldenTests.Normalize(run).TrimEnd('\n').ShouldBe(KubectlContextGcloudCliPathGoldenTests.Golden(mode, template));
    }

    private static void AssertNative(KubectlContextScriptHarness run, string mode, string plugin, Template template)
    {
        run.ExitCode.ShouldBe(0, run.Diagnostics());

        var kubeconfig = run.Stdout.Split('\n').FirstOrDefault(l => l.StartsWith("SQUID_KUBECONFIG="))?["SQUID_KUBECONFIG=".Length..].Trim() ?? "/tmp/kubectl-config-";
        var location = mode is "region" or "both" ? "europe-west1" : "europe-west1-b";
        var cluster = run.Calls.Single(c => c.StartsWith("squid-calamari kube-cluster "));

        cluster.ShouldStartWith($"squid-calamari kube-cluster --provider=gcp-gke --container-api=https://container.googleapis.com/ --project=proj --location={location} --cluster-name=gke{(mode == "internal" ? " --internal-ip" : "")} --kubeconfig={kubeconfig}");
        cluster.ShouldEndWith($" --exec-command={plugin}");
        run.Calls.ShouldContain("squid-calamari-google-env SQUID_KUBE_CREDENTIAL_FILE=set GOOGLE_SERVICE_ACCOUNT_KEY=<unset>", "the key reaches squid-calamari only through the credential file");

        CredentialFileCopy(run).ShouldBe(new Dictionary<string, string> { ["GOOGLE_SERVICE_ACCOUNT_KEY"] = KubectlContextGcloudCliPathGoldenTests.Key(mode) });
        run.Calls.ShouldNotContain(c => c.StartsWith("gcloud") || c.StartsWith("gke-gcloud-auth-plugin"));
        run.Calls.ShouldContain("kubectl config set-context --current --namespace=default");
        AssertKeyNotIn(run, KubectlContextGcloudCliPathGoldenTests.Key(mode));
        run.Stdout.ShouldContain($"  GKE token:   signed by Squid ({plugin} kube-credential)");
        run.Stdout.ShouldNotContain("SQUID_CLOUDSDK_CONFIG");
        Directory.GetDirectories(run.WorkDirectory, "gcloud-*").ShouldBeEmpty();
        Directory.GetFiles(run.WorkDirectory, "gcp-key-*").ShouldBeEmpty();

        if (template == Template.Context) run.Calls.ShouldContain("kubectl get --raw /api");
    }

    private static void AssertKeyNotIn(KubectlContextScriptHarness run, string keyJson)
    {
        foreach (var secret in new[] { keyJson, Base64(keyJson), "NOT-A-REAL-KEY" })
        {
            run.Calls.ShouldNotContain(c => c.Contains(secret), "no argv carries the key, plain or in the base64 the script renders it as");
            (run.Stdout + run.Stderr).ShouldNotContain(secret);
        }
    }

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    internal static Dictionary<string, string> CredentialFileCopy(KubectlContextScriptHarness run) => File.ReadAllLines(Path.Combine(run.WorkDirectory, "kube-cluster-credential.copy")).Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => Encoding.UTF8.GetString(Convert.FromBase64String(l[(l.IndexOf('=') + 1)..])));

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task DnsEndpointOnlyCluster_FallsBackToGcloud_ExactlyAsBefore(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = KubectlContextGcloudCliPathGoldenTests.Arrange("zone");
        var plugin = run.InstallStubCredentialPlugin();
        run.SetEnv("STUB_GKE_SIGN_IN", "dns-endpoint");

        await run.RunAsync(RenderGke(template, KubectlContextGcloudCliPathGoldenTests.Context("zone"), "kubectl get --raw /api", plugin, gcloudConnectionConfigured: false));

        run.Calls.Count(c => c.StartsWith("squid-calamari kube-cluster ")).ShouldBe(1);
        run.Stdout.ShouldContain("  GKE cluster 'gke' is reachable only through its DNS endpoint: using gcloud");

        // From here on, exactly the gcloud path of the golden: the same calls, the same output.
        var normalized = KubectlContextGcloudCliPathGoldenTests.Normalize(run).Split('\n').Where(l => !l.StartsWith("squid-calamari") && l != "  GKE cluster 'gke' is reachable only through its DNS endpoint: using gcloud");
        string.Join("\n", normalized).TrimEnd('\n').ShouldBe(KubectlContextGcloudCliPathGoldenTests.Golden("zone", template));
        Directory.GetFiles(run.WorkDirectory, "kube-cred-*").ShouldBeEmpty("the native attempt's credential file is removed before gcloud takes over");
    }

    [Fact]
    public async Task SquidCalamariFails_TheScriptStops_WithItsDiagnosis_AndDoesNotFallBackToGcloud()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = KubectlContextGcloudCliPathGoldenTests.Arrange("zone");
        var plugin = run.InstallStubCredentialPlugin();
        run.SetEnv("STUB_KUBE_CLUSTER_ERROR", "DIAGNOSIS: Squid's gcp-gke plugin could not get the cluster's kubeconfig: the cause.");

        await run.RunAsync(RenderGke(Template.Context, KubectlContextGcloudCliPathGoldenTests.Context("zone"), "echo USER-SCRIPT-RAN", plugin, gcloudConnectionConfigured: false));

        run.ExitCode.ShouldBe(1);
        run.Stderr.Trim().ShouldBe("DIAGNOSIS: Squid's gcp-gke plugin could not get the cluster's kubeconfig: the cause.");
        run.Stdout.ShouldNotContain("USER-SCRIPT-RAN");
        run.Calls.ShouldNotContain(c => c.StartsWith("gcloud"));
    }

    [Theory]
    [InlineData("cluster", "the GKE cluster name is empty. Edit the target and enter the GKE cluster name.")]
    [InlineData("project", "the GKE project is empty. Edit the target and enter the Google Cloud project ID of the cluster.")]
    [InlineData("location", "neither a GKE zone nor a region is set. Edit the target and enter the zone (zonal cluster) or region (regional cluster).")]
    public async Task MissingInput_WithSquidCalamari_FailsBeforeCallingIt_WithTheGcloudPathsMessage(string missing, string message)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = KubectlContextGcloudCliPathGoldenTests.Arrange("zone");
        var plugin = run.InstallStubCredentialPlugin();
        var gke = new KubernetesApiGcpGkeConfig { ClusterName = missing == "cluster" ? "" : "gke", Project = missing == "project" ? "" : "proj", Zone = missing == "location" ? "" : "europe-west1-b" };
        var context = Context(AccountType.GoogleCloudAccount, new GcpCredentials { JsonKey = KubectlContextGcloudCliPathGoldenTests.ServiceAccountKey() }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.GcpGke, providerConfig: gke));

        await run.RunAsync(RenderGke(Template.Context, context, "true", plugin, gcloudConnectionConfigured: false));

        run.ExitCode.ShouldBe(1);
        run.Stderr.Trim().ShouldBe($"ERROR: Cannot connect to Kubernetes target 'prod-eks': {message}");
        run.Calls.ShouldNotContain(c => c.StartsWith("squid-calamari "));
    }
}
