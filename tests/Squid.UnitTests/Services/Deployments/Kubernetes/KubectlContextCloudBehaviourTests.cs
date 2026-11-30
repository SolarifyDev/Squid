using System.IO;
using System.Linq;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// AKS / GKE branches of the kubectl-context templates under real bash: `az` / `gcloud` shims write
/// the kubeconfig their real get-credentials would, and `kubectl config` runs the REAL kubectl, so
/// the test reads the kubeconfig a real run leaves behind. The cloud CLI's context carries the
/// cluster credentials; switching to a context of our own made every AKS / GKE call anonymous.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextCloudBehaviourTests
{
    private const string Prefix = "ERROR: Cannot connect to Kubernetes target 'prod-eks': ";

    // Prints the context kubectl will use and its namespace, through the same kubeconfig the script built.
    private const string PrintContext = "echo \"CONTEXT=$(kubectl config current-context) NAMESPACE=$(kubectl config view --minify -o jsonpath='{..namespace}') USERS=$(kubectl config view -o jsonpath='{.users[*].name}')\"";

    private static ScriptContext Aks(string ns = "web") => Context(AccountType.AzureServicePrincipal, new AzureServicePrincipalCredentials { ClientId = "client", TenantId = "tenant", SubscriptionNumber = "sub", Key = "secret" }, WithNamespace(Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.AzureAks, providerConfig: new KubernetesApiAzureAksConfig { ClusterName = "aks", ResourceGroup = "rg" }), ns));

    private static ScriptContext Gke(string ns = "web") => Context(AccountType.GoogleCloudAccount, new GcpCredentials { JsonKey = "{\"type\":\"service_account\"}" }, WithNamespace(Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.GcpGke, providerConfig: new KubernetesApiGcpGkeConfig { ClusterName = "gke", Project = "proj", Zone = "us-central1-a" }), ns));

    [Fact]
    public async Task Aks_KeepsTheContextAzWrote_WithTheTargetNamespace()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();

        await run.RunAsync(Render(Template.Context, Aks(), PrintContext));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("CONTEXT=aks NAMESPACE=web USERS=clusterUser_rg_aks", customMessage: run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.Contains("squid-context") || c.Contains("squid-cluster"), run.Diagnostics());
    }

    [Fact]
    public async Task Gke_KeepsTheContextGcloudWrote_WithTheTargetNamespace()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();

        await run.RunAsync(Render(Template.Context, Gke(), PrintContext));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("CONTEXT=gke_proj_zone_gke NAMESPACE=web USERS=gke_proj_zone_gke", customMessage: run.Diagnostics());
    }

    [Theory]
    [InlineData("aks")]
    [InlineData("gke")]
    public async Task Setup_KubeconfigLeftForTheUserScript_UsesTheCloudContext(string provider)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();

        await run.RunAsync(Render(Template.Setup, provider == "aks" ? Aks() : Gke()));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        var kubeconfig = File.ReadAllText(OutputValue(run, "SQUID_KUBECONFIG"));

        kubeconfig.ShouldContain($"current-context: {(provider == "aks" ? "aks" : "gke_proj_zone_gke")}");
        kubeconfig.ShouldContain("namespace: web");
        kubeconfig.ShouldNotContain("squid-user");
    }

    [Fact]
    public async Task NonCloudTarget_StillUsesItsOwnContext()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();

        await run.RunAsync(Render(Template.Context, Context(AccountType.Token, new TokenCredentials { Token = "t" }), PrintContext));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("CONTEXT=squid-context NAMESPACE=default USERS=squid-user", customMessage: run.Diagnostics());
    }

    [Fact]
    public async Task AksEntraId_ConvertsTheKubeconfigWithKubelogin()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();
        run.SetEnv("STUB_AKS_AAD", "true");

        await run.RunAsync(Render(Template.Context, Aks()));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.ShouldContain(c => c.StartsWith("kubelogin convert-kubeconfig -l azurecli --kubeconfig "), run.Diagnostics());
    }

    [Fact]
    public async Task AksWithoutEntraId_DoesNotNeedKubelogin()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();
        run.HideTool("kubelogin");

        await run.RunAsync(Render(Template.Context, Aks()));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
    }

    // === Per-run gcloud configuration ===

    [Fact]
    public async Task Gke_EachRunSignsInToItsOwnGcloudConfig_ThenRemovesIt()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();
        run.SetEnv("CLOUDSDK_CONFIG", Path.Combine(run.WorkDirectory, "ambient-gcloud"));

        await run.RunAsync(Render(Template.Context, Gke()));
        var first = GcloudConfigsUsed(run);

        await run.RunAsync(Render(Template.Context, Gke()));
        var second = GcloudConfigsUsed(run).Except(first).ToList();

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        first.Count.ShouldBe(1, run.Diagnostics());
        second.Count.ShouldBe(1, "the second run must use a different gcloud configuration");
        first.Concat(second).ShouldAllBe(dir => !dir.Contains("ambient-gcloud"));
        first.Concat(second).ShouldAllBe(dir => !Directory.Exists(dir), "the per-run gcloud configuration must be deleted");
        run.Calls.ShouldContain("gcloud-key-readable");
    }

    [Fact]
    public async Task GkeSetup_HandsTheGcloudConfigToTheUserScript_AndRemovesTheKey()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();

        await run.RunAsync(Render(Template.Setup, Gke()));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        var gcloudConfig = OutputValue(run, "SQUID_CLOUDSDK_CONFIG");

        GcloudConfigsUsed(run).ShouldBe(new[] { gcloudConfig });
        File.Exists(Path.Combine(gcloudConfig, "credentials")).ShouldBeTrue("the user script's gke-gcloud-auth-plugin needs the signed-in configuration");
        Path.GetFileName(Path.GetDirectoryName(gcloudConfig)).ShouldBe(Path.GetFileName(run.WorkDirectory), "it must live in the work directory, which is deleted after the step");
        Directory.GetFiles(run.WorkDirectory, "gcp-key-*").ShouldBeEmpty();
        KubernetesApiScriptContextPreparer.ParseEnvironmentVariables(run.Stdout.Split('\n').ToList()).ShouldContainKeyAndValue("CLOUDSDK_CONFIG", gcloudConfig);
    }

    // === Missing tools are named ===

    public static IEnumerable<object[]> MissingToolCases()
    {
        foreach (var template in new[] { Template.Context, Template.Setup })
        {
            yield return new object[] { "az", "aks", template, "the Azure CLI (az) is not installed on the Squid server, and account 'ops' (id 5, AzureServicePrincipal) needs it to sign in to Azure. Install the Azure CLI on the server." };
            yield return new object[] { "kubelogin", "aks-aad", template, "AKS cluster 'aks' signs in with Microsoft Entra ID, which needs kubelogin, but kubelogin is not installed on the Squid server. Install kubelogin on the server, or enable 'Use admin credentials' on the target if the cluster allows local accounts." };
            yield return new object[] { "gcloud", "gke", template, "the Google Cloud CLI (gcloud) is not installed on the Squid server, and account 'ops' (id 5, GoogleCloudAccount) needs it to sign in to Google Cloud. Install the Google Cloud CLI on the server." };
            yield return new object[] { "gke-gcloud-auth-plugin", "gke", template, "gke-gcloud-auth-plugin is not installed on the Squid server, and kubectl needs it to authenticate to GKE. Install it with 'gcloud components install gke-gcloud-auth-plugin' (or the google-cloud-cli-gke-gcloud-auth-plugin package)." };
        }
    }

    [Theory]
    [MemberData(nameof(MissingToolCases))]
    public async Task MissingCloudTool_FailsNamingTheTool(string tool, string provider, Template template, string message)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.UseRealKubectlForConfig();
        run.HideTool(tool);

        if (provider == "aks-aad") run.SetEnv("STUB_AKS_AAD", "true");

        await run.RunAsync(Render(template, provider == "gke" ? Gke() : Aks()));

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        run.Stderr.Split('\n').ShouldContain(Prefix + message, run.Diagnostics());
    }

    // === PowerShell parity (pwsh is not on every dev host) ===

    [Theory]
    [InlineData("$cloudKubeconfig = @(\"AzureServicePrincipal\", \"AzureOidc\", \"GoogleCloudAccount\") -contains $ACCOUNT_TYPE")]
    [InlineData("    if ($cloudKubeconfig) {\n        & $kubectlExe config set-context --current --namespace=$namespace")]
    [InlineData("    # Set cluster\n    if (-not $cloudKubeconfig) {")]
    [InlineData("$env:CLOUDSDK_CONFIG = $gcloudConfigDir")]
    [InlineData("Remove-Item $gkeKeyFile -Force -ErrorAction SilentlyContinue")]
    [InlineData("if ($gcloudConfigDir -and (Test-Path $gcloudConfigDir -ErrorAction SilentlyContinue)) {")]
    [InlineData("if (Select-String -Path $kubeconfigPath -Pattern \"kubelogin|auth-provider\" -Quiet) {")]
    public void PowerShellTemplate_MirrorsTheBashCloudHandling(string statement)
    {
        UtilService.GetEmbeddedScriptContent("KubectlContext.ps1").Replace("\r\n", "\n").ShouldContain(statement, customMessage: "drift detected — KubectlContext.ps1 must handle AKS / GKE like KubectlContext.sh");
    }

    private static KubernetesApiEndpointDto WithNamespace(KubernetesApiEndpointDto endpoint, string ns)
    {
        endpoint.Namespace = ns;

        return endpoint;
    }

    private static string OutputValue(KubectlContextScriptHarness run, string key) => run.Stdout.Split('\n').Single(l => l.StartsWith(key + "="))[(key.Length + 1)..].Trim();

    private static List<string> GcloudConfigsUsed(KubectlContextScriptHarness run) => run.Calls.Where(c => c.StartsWith("gcloud-env CLOUDSDK_CONFIG=")).Select(c => c["gcloud-env CLOUDSDK_CONFIG=".Length..]).Distinct().ToList();
}
