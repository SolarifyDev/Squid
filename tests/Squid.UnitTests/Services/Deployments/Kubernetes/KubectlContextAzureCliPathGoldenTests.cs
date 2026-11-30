using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// Non-breaking proof for AKS wherever squid-calamari is not the token plugin: every Azure mode (service principal and
/// OIDC; Entra ID cluster, local-accounts cluster, admin credentials; Azure CLI or kubelogin missing), in both bash
/// templates, runs exactly as it did before native AKS tokens — the same az / kubelogin / kubectl calls with the same
/// arguments and the same output. AzureCliPath.golden.txt was captured by running the templates of the commit before
/// native AKS tokens (15d5bf58) through this harness with these inputs; it must only change when the Azure CLI path is
/// changed on purpose.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextAzureCliPathGoldenTests
{
    public static readonly string[] Modes = { "sp", "sp-local", "sp-admin", "sp-noaz", "sp-nokubelogin", "oidc", "oidc-local", "oidc-admin" };

    public static IEnumerable<object[]> Cases() => Modes.SelectMany(m => new[] { new object[] { m, Template.Context }, new object[] { m, Template.Setup } });

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task WithoutSquidCalamari_EveryAzureMode_RunsExactlyAsBefore(string mode, Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = Arrange(mode);

        await run.RunAsync(Render(template, Context(mode), "kubectl get --raw /api", credentialPlugin: null));

        Normalize(run).TrimEnd('\n').ShouldBe(Golden(mode, template));
    }

    internal static KubectlContextScriptHarness Arrange(string mode)
    {
        var run = new KubectlContextScriptHarness();

        if (!mode.Contains("-local") && !mode.Contains("-admin")) run.SetEnv("STUB_AKS_AAD", "true");
        if (mode.EndsWith("-noaz")) run.HideTool("az");
        if (mode.EndsWith("-nokubelogin")) run.HideTool("kubelogin");

        return run;
    }

    internal static string Normalize(KubectlContextScriptHarness run)
    {
        var text = $"exit={run.ExitCode}\n" + string.Join("\n", run.Calls) + "\n--stdout--\n" + run.Stdout + "--stderr--\n" + run.Stderr;

        return Regex.Replace(text.Replace("/private" + run.WorkDirectory, "<work>").Replace(run.WorkDirectory, "<work>"), @"(kubectl-config|azure-cli|cred-azure|kube-cred|script)-[A-Za-z0-9]+", "$1-X");
    }

    internal static string Golden(string mode, Template template)
    {
        var sections = File.ReadAllText(GoldenPath()).Split("### ", StringSplitOptions.RemoveEmptyEntries);
        var section = sections.Single(s => s.StartsWith($"{mode} {template}\n", StringComparison.Ordinal));

        return section[(section.IndexOf('\n') + 1)..].TrimEnd('\n');
    }

    internal static string GoldenPath() => Path.Combine(RepositoryRoot(), "tests/Squid.UnitTests/Services/Deployments/Kubernetes/AzureCliPath.golden.txt");

    internal static ScriptContext Context(string mode)
    {
        var aks = new KubernetesApiAzureAksConfig { ClusterName = "aks", ResourceGroup = "rg", UseAdminCredentials = mode.EndsWith("-admin") };
        var endpoint = Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.AzureAks, providerConfig: aks);

        return mode.StartsWith("oidc")
            ? KubectlContextScriptHarness.Context(AccountType.AzureOidc, new AzureOidcCredentials { ClientId = "client-id", TenantId = "tenant-id", SubscriptionNumber = "sub-id", Jwt = "federated-jwt" }, endpoint)
            : KubectlContextScriptHarness.Context(AccountType.AzureServicePrincipal, new AzureServicePrincipalCredentials { ClientId = "client-id", TenantId = "tenant-id", SubscriptionNumber = "sub-id", Key = "client-secret" }, endpoint);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Squid.sln"))) directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Squid.sln not found above the test output directory");
    }
}
