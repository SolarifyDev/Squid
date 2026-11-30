using System.IO;
using System.Linq;
using System.Text;
using Squid.CloudAuth.Azure;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// One run per cell of the AKS matrix, for the bash templates: account type (service principal, OIDC) × Azure cloud (the
/// three squid-calamari signs in to, and one it does not) × admin credentials or not × squid-calamari shipped or not ×
/// Context / Setup template. Where squid-calamari signs in, the script asks it for the cluster with exactly that cloud's
/// hosts and the account's secret only in the credential file; everywhere else the run is byte-for-byte the Azure CLI
/// path of AzureCliPath.golden.txt (captured before native AKS existed). The plugin is the harness stub; the native
/// binary's own behaviour is covered end to end in <see cref="KubectlContextNativeAksTokenTests"/>.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextAksModeMatrixTests
{
    private static readonly string[] Clouds = { "AzureCloud", "AzureChinaCloud", "AzureUSGovernment", "AzureGermanCloud" };

    public static IEnumerable<object[]> Cells() =>
        from account in new[] { "sp", "oidc" }
        from cloud in Clouds
        from admin in new[] { false, true }
        from shipped in new[] { true, false }
        from template in new[] { Template.Context, Template.Setup }
        select new object[] { account, cloud, admin, shipped, template };

    [Theory]
    [MemberData(nameof(Cells))]
    public async Task EveryAksMode_SignsInNatively_OnlyWhereSquidCalamariCan_ElseRunsExactlyAsBefore(string account, string cloud, bool admin, bool shipped, Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        var mode = admin ? $"{account}-admin" : account;
        using var run = KubectlContextAzureCliPathGoldenTests.Arrange(mode);
        var plugin = shipped ? run.InstallStubCredentialPlugin() : null;

        await run.RunAsync(Render(template, KubectlContextAzureCliPathGoldenTests.Context(mode), "kubectl get --raw /api", plugin, cloud));

        if (shipped && !admin && AzureClouds.Find(cloud) != null)
        {
            AssertNative(run, account, AzureClouds.Find(cloud), plugin, template);
            return;
        }

        KubectlContextAzureCliPathGoldenTests.Normalize(run).TrimEnd('\n').ShouldBe(KubectlContextAzureCliPathGoldenTests.Golden(mode, template));
    }

    private static void AssertNative(KubectlContextScriptHarness run, string account, AzureCloud cloud, string plugin, Template template)
    {
        run.ExitCode.ShouldBe(0, run.Diagnostics());

        var kubeconfig = run.Stdout.Split('\n').FirstOrDefault(l => l.StartsWith("SQUID_KUBECONFIG="))?["SQUID_KUBECONFIG=".Length..].Trim() ?? "/tmp/kubectl-config-";
        var cluster = run.Calls.Single(c => c.StartsWith("squid-calamari kube-cluster "));

        cluster.ShouldStartWith($"squid-calamari kube-cluster --provider=azure-aks --authority-host={cloud.AuthorityHost.AbsoluteUri} --tenant-id=tenant-id --client-id=client-id --login={(account == "sp" ? "spn" : "workloadidentity")} --resource-manager={cloud.ResourceManager.AbsoluteUri} --subscription-id=sub-id --resource-group=rg --cluster-name=aks --kubeconfig={kubeconfig}");
        cluster.ShouldEndWith($" --exec-command={plugin}");
        run.Calls.ShouldContain("squid-calamari-azure-env SQUID_KUBE_CREDENTIAL_FILE=set AZURE_CLIENT_SECRET=<unset> AZURE_FEDERATED_TOKEN=<unset>", "the secret reaches squid-calamari only through the credential file");

        CredentialFileCopy(run).ShouldBe(account == "sp" ? new Dictionary<string, string> { ["AZURE_CLIENT_SECRET"] = "client-secret" } : new Dictionary<string, string> { ["AZURE_FEDERATED_TOKEN"] = "federated-jwt" });
        run.Calls.ShouldNotContain(c => c.StartsWith("az ") || c.StartsWith("kubelogin "));
        run.Calls.ShouldContain("kubectl config set-context --current --namespace=default");
        run.Calls.ShouldNotContain(c => c.Contains("client-secret") || c.Contains("federated-jwt"));
        run.Calls.ShouldNotContain(c => c.Contains(Base64("client-secret")) || c.Contains(Base64("federated-jwt")), "nor in the base64 the script renders it as");
        run.Stdout.ShouldContain($"  AKS token:   signed by Squid ({plugin} kube-credential)");
        run.Stdout.ShouldNotContain("SQUID_AZURE_CONFIG_DIR");
        Directory.GetDirectories(run.WorkDirectory, "azure-cli-*").ShouldBeEmpty();

        if (template == Template.Context) run.Calls.ShouldContain("kubectl get --raw /api");
    }

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static Dictionary<string, string> CredentialFileCopy(KubectlContextScriptHarness run) => File.ReadAllLines(Path.Combine(run.WorkDirectory, "kube-cluster-credential.copy")).Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => Encoding.UTF8.GetString(Convert.FromBase64String(l[(l.IndexOf('=') + 1)..])));

    [Theory]
    [InlineData("sp", Template.Context)]
    [InlineData("sp", Template.Setup)]
    [InlineData("oidc", Template.Context)]
    [InlineData("oidc", Template.Setup)]
    public async Task EmptySecret_WithSquidCalamari_FailsWithTheSameMessageAsTheAzureCliPath(string account, Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = KubectlContextAzureCliPathGoldenTests.Arrange(account);
        var plugin = run.InstallStubCredentialPlugin();
        var context = account == "sp"
            ? Context(Squid.Message.Enums.AccountType.AzureServicePrincipal, new Squid.Message.Models.Deployments.Account.AzureServicePrincipalCredentials { ClientId = "c", TenantId = "t", SubscriptionNumber = "s", Key = "" }, Endpoint(clusterUrl: "", providerType: Squid.Message.Enums.KubernetesApiEndpointProviderType.AzureAks, providerConfig: new Squid.Message.Models.Deployments.Machine.KubernetesApiAzureAksConfig { ClusterName = "aks", ResourceGroup = "rg" }))
            : Context(Squid.Message.Enums.AccountType.AzureOidc, new Squid.Message.Models.Deployments.Account.AzureOidcCredentials { ClientId = "c", TenantId = "t", SubscriptionNumber = "s", Jwt = "" }, Endpoint(clusterUrl: "", providerType: Squid.Message.Enums.KubernetesApiEndpointProviderType.AzureAks, providerConfig: new Squid.Message.Models.Deployments.Machine.KubernetesApiAzureAksConfig { ClusterName = "aks", ResourceGroup = "rg" }));

        await run.RunAsync(Render(template, context, "true", plugin));

        run.ExitCode.ShouldBe(1);
        run.Stderr.Trim().ShouldBe(account == "sp"
            ? $"ERROR: Cannot connect to Kubernetes target 'prod-eks': the client secret of account 'ops' (id 5, AzureServicePrincipal) is empty. Edit the Azure account and enter the client secret."
            : $"ERROR: Cannot connect to Kubernetes target 'prod-eks': the federated (OIDC) token of account 'ops' (id 5, AzureOidc) is empty. Edit the Azure OIDC account and provide the token.");
        run.Calls.ShouldNotContain(c => c.StartsWith("squid-calamari "));
    }

    [Theory]
    [InlineData("--client-id", "the Client (application) ID of account 'ops' (id 5, AzureServicePrincipal) is empty. Edit the Azure account and enter the application ID.")]
    [InlineData("--tenant-id", "the Tenant ID of account 'ops' (id 5, AzureServicePrincipal) is empty. Edit the Azure account and enter the tenant (directory) ID.")]
    [InlineData("--subscription-id", "the Subscription ID of account 'ops' (id 5, AzureServicePrincipal) is empty. Edit the Azure account and enter the subscription ID.")]
    [InlineData("--cluster-name", "the AKS cluster name is empty. Edit the target and enter the AKS cluster name.")]
    [InlineData("--resource-group", "the AKS resource group is empty. Edit the target and enter the resource group of the AKS cluster.")]
    public async Task MissingInput_WithSquidCalamari_FailsBeforeCallingIt_WithTheAzureCliPathsMessage(string missing, string message)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = KubectlContextAzureCliPathGoldenTests.Arrange("sp");
        var plugin = run.InstallStubCredentialPlugin();
        var credentials = new Squid.Message.Models.Deployments.Account.AzureServicePrincipalCredentials { ClientId = missing == "--client-id" ? "" : "c", TenantId = missing == "--tenant-id" ? "" : "t", SubscriptionNumber = missing == "--subscription-id" ? "" : "s", Key = "k" };
        var aks = new Squid.Message.Models.Deployments.Machine.KubernetesApiAzureAksConfig { ClusterName = missing == "--cluster-name" ? "" : "aks", ResourceGroup = missing == "--resource-group" ? "" : "rg" };

        await run.RunAsync(Render(Template.Context, Context(Squid.Message.Enums.AccountType.AzureServicePrincipal, credentials, Endpoint(clusterUrl: "", providerType: Squid.Message.Enums.KubernetesApiEndpointProviderType.AzureAks, providerConfig: aks)), "true", plugin));

        run.ExitCode.ShouldBe(1);
        run.Stderr.Trim().ShouldBe($"ERROR: Cannot connect to Kubernetes target 'prod-eks': {message}");
        run.Calls.ShouldNotContain(c => c.StartsWith("squid-calamari "));
    }

    [Fact]
    public async Task SquidCalamariFails_TheScriptStops_WithItsDiagnosis_AndDoesNotFallBackToTheAzureCli()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = KubectlContextAzureCliPathGoldenTests.Arrange("sp");
        var plugin = run.InstallStubCredentialPlugin();
        run.SetEnv("STUB_KUBE_CLUSTER_ERROR", "DIAGNOSIS: Squid's azure-aks plugin could not get the cluster's kubeconfig: the cause.");

        await run.RunAsync(Render(Template.Context, KubectlContextAzureCliPathGoldenTests.Context("sp"), "echo USER-SCRIPT-RAN", plugin));

        run.ExitCode.ShouldBe(1);
        run.Stderr.Trim().ShouldBe("DIAGNOSIS: Squid's azure-aks plugin could not get the cluster's kubeconfig: the cause.");
        run.Stdout.ShouldNotContain("USER-SCRIPT-RAN");
        run.Calls.ShouldNotContain(c => c.StartsWith("az "));
    }
}
