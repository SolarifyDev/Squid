using System.IO;
using System.Linq;
using System.Text;
using Squid.CloudAuth.Azure;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Models.Deployments.Execution;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// KubectlContext.ps1 executed under real pwsh with the stub kubectl / az / kubelogin / squid-calamari (see
/// <see cref="KubectlContextScriptHarness"/>): the PowerShell twin of the bash AKS wiring, across account types, clouds, admin
/// credentials and squid-calamari shipped or not. Runs wherever pwsh is on PATH (GitHub's Ubuntu runners have it); the
/// failure-message drift pin in KubectlContextScriptBehaviourTests covers hosts without it.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextPowerShellAksTokenTests
{
    private static ScriptContext PowerShell(string mode)
    {
        var context = KubectlContextAzureCliPathGoldenTests.Context(mode);
        context.Syntax = ScriptSyntax.PowerShell;

        return context;
    }

    [Fact]
    public void OnGitHubActions_PowerShellIsOnPath_SoThesePinsNeverSkipSilently()
    {
        // The tests in this class return early without pwsh (dev hosts); the ubuntu-latest runner of tests.yml has it.
        // If a runner image ever drops it, this fails instead of the PowerShell template going untested.
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;

        FindPowerShell().ShouldNotBeNull("pwsh is not on PATH on this CI runner, so every KubectlContext.ps1 test would skip; install PowerShell in the workflow");
    }

    public static IEnumerable<object[]> NativeCells() => from account in new[] { "sp", "oidc" } from cloud in new[] { "AzureCloud", "AzureChinaCloud", "AzureUSGovernment" } select new object[] { account, cloud };

    [Theory]
    [MemberData(nameof(NativeCells))]
    public async Task Native_AsksSquidCalamariForTheCluster_InTheCloudsHosts_SecretOnlyInTheCredentialFile(string account, string cloudName)
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        var cloud = AzureClouds.Find(cloudName);
        using var run = KubectlContextAzureCliPathGoldenTests.Arrange(account);
        var plugin = run.InstallStubCredentialPlugin();

        await run.RunPowerShellAsync(Render(Template.Context, PowerShell(account), "Write-Host \"CREDENTIAL-FILE=$($script:kubeCredentialFile)\"; Write-Host \"ENV=[$env:SQUID_KUBE_CREDENTIAL_FILE]\"", plugin, cloudName));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        var cluster = run.Calls.Single(c => c.StartsWith("squid-calamari kube-cluster "));
        cluster.ShouldStartWith($"squid-calamari kube-cluster --provider=azure-aks --authority-host={cloud.AuthorityHost.AbsoluteUri} --tenant-id=tenant-id --client-id=client-id --login={(account == "sp" ? "spn" : "workloadidentity")} --resource-manager={cloud.ResourceManager.AbsoluteUri} --subscription-id=sub-id --resource-group=rg --cluster-name=aks --kubeconfig=");
        cluster.ShouldEndWith($" --exec-command={plugin}");
        run.Calls.ShouldContain("squid-calamari-azure-env SQUID_KUBE_CREDENTIAL_FILE=set AZURE_CLIENT_SECRET=<unset> AZURE_FEDERATED_TOKEN=<unset>");
        run.Calls.ShouldContain("kubectl config set-context --current --namespace=default");
        run.Calls.ShouldNotContain(c => c.StartsWith("az ") || c.StartsWith("kubelogin "));
        run.Calls.ShouldNotContain(c => c.Contains("client-secret") || c.Contains("federated-jwt"));
        run.Stdout.ShouldContain($"  AKS token:   signed by Squid ({plugin} kube-credential)");

        CredentialFileCopy(run).ShouldBe(account == "sp" ? new Dictionary<string, string> { ["AZURE_CLIENT_SECRET"] = "client-secret" } : new Dictionary<string, string> { ["AZURE_FEDERATED_TOKEN"] = "federated-jwt" });
        var credentialFile = run.Stdout.Split('\n').Single(l => l.StartsWith("CREDENTIAL-FILE="))["CREDENTIAL-FILE=".Length..].Trim();
        File.Exists(credentialFile).ShouldBeFalse("the script's finally block deletes the credential file");
        run.Stdout.ShouldContain("ENV=[]", Case.Sensitive, "the credential file is named to squid-calamari only, not to the user script's processes");
    }

    public static IEnumerable<object[]> CliCells() => new[]
    {
        new object[] { "sp", true, "AzureCloud", false },
        new object[] { "oidc", true, "AzureCloud", false },
        new object[] { "sp-admin", true, "AzureCloud", true },
        new object[] { "oidc-admin", true, "AzureCloud", true },
        new object[] { "sp", true, "AzureGermanCloud", false },
        new object[] { "sp", false, "AzureCloud", false },
        new object[] { "oidc", false, "AzureCloud", false },
        new object[] { "sp-admin", false, "AzureCloud", true }
    };

    [Theory]
    [MemberData(nameof(CliCells))]
    public async Task WhereSquidCalamariDoesNotSignIn_TheAzureCliPathIsUnchanged(string mode, bool shipped, string cloud, bool admin)
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = KubectlContextAzureCliPathGoldenTests.Arrange(mode);
        var plugin = shipped ? run.InstallStubCredentialPlugin() : null;

        await run.RunPowerShellAsync(Render(Template.Context, PowerShell(mode), "Write-Host done", plugin, cloud));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.StartsWith("squid-calamari "));
        AzureCliCalls(run).ShouldBe(ExpectedAzureCliCalls(mode, admin));
        run.Stdout.ShouldNotContain("AKS token:");
    }

    [Fact]
    public async Task LocalAccountsCluster_FallsBackToTheAzureCli()
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = KubectlContextAzureCliPathGoldenTests.Arrange("sp-local");
        var plugin = run.InstallStubCredentialPlugin();
        run.SetEnv("STUB_AKS_SIGN_IN", "local-accounts");

        await run.RunPowerShellAsync(Render(Template.Context, PowerShell("sp-local"), "Write-Host \"CREDENTIAL-FILE=[$($script:kubeCredentialFile)]\"", plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("  AKS cluster 'aks' signs in with local accounts: using the Azure CLI");
        run.Stdout.ShouldContain("CREDENTIAL-FILE=[]");
        AzureCliCalls(run).ShouldBe(ExpectedAzureCliCalls("sp-local", admin: true));
    }

    [Fact]
    public async Task SquidCalamariFails_TheScriptStops_WithItsDiagnosis()
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = KubectlContextAzureCliPathGoldenTests.Arrange("sp");
        var plugin = run.InstallStubCredentialPlugin();
        run.SetEnv("STUB_KUBE_CLUSTER_ERROR", "DIAGNOSIS: Squid's azure-aks plugin could not get the cluster's kubeconfig: the cause.");

        await run.RunPowerShellAsync(Render(Template.Context, PowerShell("sp"), "Write-Host USER-SCRIPT-RAN", plugin));

        run.ExitCode.ShouldBe(1);
        run.Stderr.ShouldContain("DIAGNOSIS: Squid's azure-aks plugin could not get the cluster's kubeconfig: the cause.");
        run.Stdout.ShouldNotContain("USER-SCRIPT-RAN");
        run.Calls.ShouldNotContain(c => c.StartsWith("az "));
    }

    [Theory]
    [InlineData("sp", "the client secret of account 'ops' (id 5, AzureServicePrincipal) is empty. Edit the Azure account and enter the client secret.")]
    [InlineData("oidc", "the federated (OIDC) token of account 'ops' (id 5, AzureOidc) is empty. Edit the Azure OIDC account and provide the token.")]
    public async Task EmptySecret_WithSquidCalamari_FailsWithTheAzureCliPathsMessage(string account, string message)
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = KubectlContextAzureCliPathGoldenTests.Arrange(account);
        var plugin = run.InstallStubCredentialPlugin();
        var context = PowerShell(account);
        var data = context.Endpoint.GetAccountData();
        context.Endpoint.SetAccountData(data.AuthenticationAccountType, data.CredentialsJson.Replace("client-secret", "").Replace("federated-jwt", ""), $"account 'ops' (id 5, {data.AuthenticationAccountType})");

        await run.RunPowerShellAsync(Render(Template.Context, context, "Write-Host done", plugin));

        run.ExitCode.ShouldBe(1);
        run.Stderr.ShouldContain($"ERROR: Cannot connect to Kubernetes target 'prod-eks': {message}");
        run.Calls.ShouldNotContain(c => c.StartsWith("squid-calamari "));
    }

    private static string[] AzureCliCalls(KubectlContextScriptHarness run) => run.Calls.Where(c => c.StartsWith("az ") || c.StartsWith("kubelogin ")).Select(c => System.Text.RegularExpressions.Regex.Replace(c, @"\S*kubectl-config-[0-9a-f]+\.yaml", "<kubeconfig>")).ToArray();

    // The calls of the golden's bash Azure CLI path; the PowerShell template has always made the same ones.
    private static string[] ExpectedAzureCliCalls(string mode, bool admin)
    {
        var login = mode.StartsWith("oidc") ? "az login --service-principal --federated-token federated-jwt -u client-id --tenant tenant-id" : "az login --service-principal -u client-id -p client-secret --tenant tenant-id";
        var calls = new List<string> { login, "az account set --subscription sub-id", $"az aks get-credentials --resource-group rg --name aks --file <kubeconfig> --overwrite-existing{(mode.EndsWith("-admin") ? " --admin" : "")}" };

        if (!admin && !mode.EndsWith("-local")) calls.Add("kubelogin convert-kubeconfig -l azurecli --kubeconfig <kubeconfig>");

        return calls.ToArray();
    }

    private static Dictionary<string, string> CredentialFileCopy(KubectlContextScriptHarness run) => File.ReadAllLines(Path.Combine(run.WorkDirectory, "kube-cluster-credential.copy")).Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => Encoding.UTF8.GetString(Convert.FromBase64String(l[(l.IndexOf('=') + 1)..])));
}
