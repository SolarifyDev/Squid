using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// E2E (high fidelity): the real kubectl-context templates under bash, the real kubectl and the real squid-calamari built
/// from this branch, with no Azure CLI and no kubelogin, against <see cref="FakeAzureServer"/>: a local Microsoft Entra ID
/// that checks every sign-in, a local Azure Resource Manager that hands out the cluster's kubeconfig (with the API
/// server's real CA, so kubectl verifies TLS), and a local AKS API server that accepts only a JWT for the cluster's server
/// application. Covers both Azure account types, both templates, the local-accounts fallback to the Azure CLI, every
/// failure with its exact verdict, token refresh, parallel isolation, and that no secret reaches an argv, a log, the
/// kubeconfig or a leftover file.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextNativeAksTokenTests
{
    private const string Tenant = "72f988bf-86f1-41af-91ab-2d7cd011db47";
    private const string Client = "11111111-2222-3333-4444-555555555555";

    // Unique per test run, so a leak scan cannot be confused by another run's files.
    private static readonly string Secret = $"aks-secret-{Guid.NewGuid():N}~/+=";

    private static readonly FakeAzureServer.App SecretApp = new(Tenant, Client, Secret: Secret);

    private static string RealPlugin => Path.Combine(AppContext.BaseDirectory, "squid-calamari");

    // === Success: no az, no kubelogin; kubectl runs squid-calamari and the cluster accepts the Entra ID token ===

    [Fact]
    public async Task ServicePrincipal_InsideTheScript_ClusterAcceptsTheToken_NoAzureCli_NoSecretLeaked()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var azure = await FakeAzureServer.StartAsync(SecretApp);
        using var run = NativeRun(out var plugin);

        await run.RunAsync(Script(Template.Context, ServicePrincipal(), azure, CopyKubeconfigThen("\"$KUBECTL_EXE\" get --raw /api"), plugin));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{azure.Describe()}");
        azure.ApiAccepted.ShouldBeTrue(azure.Describe());
        run.Stdout.ShouldContain($"  AKS token:   signed by Squid ({plugin} kube-credential)");
        run.Calls.ShouldNotContain(c => c.StartsWith("az ") || c.StartsWith("kubelogin "));

        azure.Of("token").Select(r => r.Verdict).ShouldBe(new[] { $"issued for {azure.ArmResource} to {Client}", $"issued for {FakeAzureServer.DefaultServerId} to {Client}" });
        azure.Of("arm").Single().Path.ShouldBe("/subscriptions/sub-1/resourceGroups/rg-1/providers/Microsoft.ContainerService/managedClusters/aks-1/listClusterUserCredential?api-version=2024-02-01&format=exec");

        var exec = KubeconfigExec(CopiedKubeconfig(run), CopiedKubeconfigDirectory(run));
        exec.Command.ShouldBe(plugin);
        exec.Args.ShouldBe(new[] { "kube-credential", "--provider=azure-aks", $"--authority-host={azure.Url}", $"--tenant-id={Tenant}", $"--client-id={Client}", "--login=spn", $"--server-id={FakeAzureServer.DefaultServerId}" });
        exec.Env.Keys.ShouldBe(new[] { "SQUID_KUBE_CREDENTIAL_FILE" });
        File.Exists(exec.Env["SQUID_KUBE_CREDENTIAL_FILE"]).ShouldBeFalse("the script deletes the credential file when it ends");
        ReadCredentialFile(Path.Combine(run.WorkDirectory, "credential.copy")).ShouldBe(new Dictionary<string, string> { ["AZURE_CLIENT_SECRET"] = Secret });

        AssertNoSecretLeaked(run, Secret);
        PluginArgv(run).Select(a => a.Split(' ')[0]).ShouldBe(new[] { "kube-cluster", "kube-credential" });
    }

    [Fact]
    public async Task ServicePrincipal_SetupKubeconfig_AuthenticatesASeparateProcess_WithItsOwnCa()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var azure = await FakeAzureServer.StartAsync(SecretApp);
        using var run = NativeRun(out var plugin);

        await run.RunAsync(Script(Template.Setup, ServicePrincipal(), azure, credentialPlugin: plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldNotContain("SQUID_AZURE_CONFIG_DIR", Case.Sensitive, "no Azure CLI configuration is made or handed on");

        // Like a PowerShell / Python user script: a new process with only the kubeconfig, no Azure variables.
        var (exit, output) = await RunKubectlAsync(SetupKubeconfig(run), "get", "--raw", "/api");

        exit.ShouldBe(0, $"{output}\n{azure.Describe()}");
        azure.ApiAccepted.ShouldBeTrue(azure.Describe());

        var kubeconfig = File.ReadAllText(SetupKubeconfig(run));
        kubeconfig.ShouldNotContain("insecure-skip-tls-verify", Case.Sensitive, "kubectl verifies the API server with the CA AKS returned");
        kubeconfig.ShouldNotContain(Secret);
        File.GetUnixFileMode(SetupKubeconfig(run)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var credentialFile = KubeconfigExec(SetupKubeconfig(run)).Env["SQUID_KUBE_CREDENTIAL_FILE"];
        Path.GetFileName(Path.GetDirectoryName(credentialFile)).ShouldBe(Path.GetFileName(run.WorkDirectory.TrimEnd('/')), "the credential file lives in the step's work directory, deleted with it");
        File.GetUnixFileMode(credentialFile).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        ReadCredentialFile(credentialFile).ShouldBe(new Dictionary<string, string> { ["AZURE_CLIENT_SECRET"] = Secret });
        (output + run.Stdout + run.Stderr + string.Join("\n", run.Calls)).ShouldNotContain(Secret);
    }

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task Oidc_FederatedTokenIsTheClientAssertion_ClusterAcceptsTheToken(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        var federated = FakeAzureServer.FederatedToken(DateTimeOffset.UtcNow.AddHours(1));
        await using var azure = await FakeAzureServer.StartAsync(new FakeAzureServer.App(Tenant, Client, FederatedToken: federated));
        using var run = NativeRun(out var plugin);

        await run.RunAsync(Script(template, Oidc(federated), azure, "\"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{azure.Describe()}");

        if (template == Template.Setup) (await RunKubectlAsync(SetupKubeconfig(run), "get", "--raw", "/api")).ExitCode.ShouldBe(0, azure.Describe());

        azure.ApiAccepted.ShouldBeTrue(azure.Describe());
        azure.Of("token").ShouldAllBe(r => System.Web.HttpUtility.ParseQueryString(r.Body)["client_assertion"] == federated && System.Web.HttpUtility.ParseQueryString(r.Body)["client_secret"] == null);
        AssertNoSecretLeaked(run, federated, includeWorkDirectory: template == Template.Context);
    }

    [Fact]
    public async Task TokenRefresh_EachKubectlRunAsksThePluginAgain_AndGetsAFreshToken()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var azure = await FakeAzureServer.StartAsync(SecretApp);
        azure.TokenLifetime = TimeSpan.FromSeconds(2);
        using var run = NativeRun(out var plugin);

        // The first token has expired (the API server would refuse it) by the time the second kubectl asks.
        await run.RunAsync(Script(Template.Context, ServicePrincipal(), azure, "\"$KUBECTL_EXE\" get --raw /api && sleep 2.5 && \"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldBe(0, $"{run.Diagnostics()}\n{azure.Describe()}");
        PluginArgv(run).Count(a => a.StartsWith("kube-credential ")).ShouldBe(2, run.Diagnostics());
        azure.Of("api").Where(r => r.Verdict.StartsWith("accepted")).Select(r => r.Verdict).Distinct().Count().ShouldBe(2, azure.Describe());
    }

    // === Local accounts: the Azure CLI path, exactly as before ===

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task LocalAccountsCluster_KeepsTheAzureCli_ExactlyAsBefore_AndItsKeyIsNeverWritten(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        await using var azure = await FakeAzureServer.StartAsync(SecretApp);
        azure.LocalAccounts = true;

        // The stub az / kubelogin of the harness stand in for the Azure CLI; the real squid-calamari answers first.
        using var run = new KubectlContextScriptHarness();
        var plugin = Path.Combine(run.PluginDirectory, "squid-calamari-argv");
        File.WriteAllText(plugin, $"#!/bin/bash\nprintf 'plugin-argv %s\\n' \"$*\" >> \"$STUB_LOG\"\nexec '{RealPlugin}' \"$@\"\n");
        File.SetUnixFileMode(plugin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot) run.SetEnv("DOTNET_ROOT", dotnetRoot);

        await run.RunAsync(Script(template, ServicePrincipal(), azure, "kubectl get --raw /api", plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("  AKS cluster 'aks-1' signs in with local accounts: using the Azure CLI");
        run.Stdout.ShouldNotContain("AKS token:");
        azure.Of("arm").Count().ShouldBe(1);

        // From here on, exactly the Azure CLI path of the golden (sp-local): az login, account set, get-credentials.
        var cli = run.Calls.Where(c => !c.StartsWith("plugin-argv ")).ToList();
        cli[0].ShouldBe($"az login --service-principal -u {Client} -p {Secret} --tenant {Tenant}");
        cli[1].ShouldBe("az account set --subscription sub-1");
        cli[2].ShouldStartWith("az aks get-credentials --resource-group rg-1 --name aks-1 --file ");
        cli[2].ShouldEndWith(" --overwrite-existing");
        cli[3].ShouldBe("kubectl config set-context --current --namespace=default");
        cli.ShouldNotContain(c => c.StartsWith("kubelogin "));
        LeakedFiles(FakeAzureServer.LocalAccountKey, run.WorkDirectory).ShouldBeEmpty();
        Directory.GetFiles(run.WorkDirectory, "kube-cred-*").ShouldBeEmpty("the native attempt's credential file is removed before the Azure CLI takes over");
    }

    // === Failures: each names its real cause ===

    public static IEnumerable<object[]> SignInRefusals() => new[]
    {
        new object[] { "wrong-secret", "Azure rejected the client secret: AADSTS7000215 — the secret is wrong. Use the secret's value, not its id." },
        new object[] { "wrong-tenant", "Azure does not know this tenant: AADSTS90002 — check the tenant id." },
        new object[] { "unknown-app", "Azure does not know this application (client) id in the tenant: AADSTS700016." },
        new object[] { "disabled-app", "Azure refused the sign-in: AADSTS7000112: Application '11111111-2222-3333-4444-555555555555' is disabled." },
        new object[] { "expired-federated-token", "Azure rejected the federated token: AADSTS700024 — it has expired or does not match the application's federated credential." },
        new object[] { "unknown-federated-token", "Azure rejected the federated token: AADSTS70021 — it has expired or does not match the application's federated credential." }
    };

    [Theory]
    [MemberData(nameof(SignInRefusals))]
    public async Task SignInRefused_ScriptFailsWithOneDiagnosis_NamingTheCause_AndNeverCallsArm(string mode, string cause)
    {
        if (OperatingSystem.IsWindows()) return;

        var federated = FakeAzureServer.FederatedToken(DateTimeOffset.UtcNow.AddHours(1));
        var expired = FakeAzureServer.FederatedToken(DateTimeOffset.UtcNow.AddMinutes(-5));
        await using var azure = await FakeAzureServer.StartAsync(new FakeAzureServer.App(Tenant, Client, Secret: "the-real-secret", FederatedToken: mode == "expired-federated-token" ? expired : federated, Disabled: mode == "disabled-app"));
        using var run = NativeRun(out var plugin);

        var context = mode switch
        {
            "wrong-tenant" => ServicePrincipal(tenant: "00000000-0000-0000-0000-000000000000"),
            "unknown-app" => ServicePrincipal(client: "99999999-0000-0000-0000-000000000000"),
            "expired-federated-token" => Oidc(expired),
            "unknown-federated-token" => Oidc(FakeAzureServer.FederatedToken(DateTimeOffset.UtcNow.AddHours(1))),
            _ => ServicePrincipal()
        };

        await run.RunAsync(Script(Template.Context, context, azure, KubernetesApiHealthCheckStrategy.HealthCheckScript, plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        Verdict(run).ShouldStartWith($"DIAGNOSIS: Squid's azure-aks plugin could not get the cluster's kubeconfig: {cause} (while signing in application ", Case.Sensitive, run.Diagnostics());
        Classify(run).ShouldBe(Verdict(run)["DIAGNOSIS: ".Length..]);
        azure.Of("arm").ShouldBeEmpty();
        azure.Of("api").ShouldBeEmpty("without a kubeconfig kubectl never reaches the cluster");
        AssertNoSecretLeaked(run, Secret);
        AssertNoSecretLeaked(run, federated);
    }

    public static IEnumerable<object[]> ArmRefusals() => new[]
    {
        new object[] { "no-permission", $"Azure refused to list the user credentials of AKS cluster 'aks-1' in resource group 'rg-1' of subscription 'sub-1': AuthorizationFailed — give application {Client} in tenant {Tenant} a role that allows Microsoft.ContainerService/managedClusters/listClusterUserCredential/action on the cluster, such as 'Azure Kubernetes Service Cluster User Role'." },
        new object[] { "wrong-cluster", "AKS cluster 'aks-2' in resource group 'rg-1' of subscription 'sub-1' was not found: ResourceNotFound — fix the AKS cluster name or resource group on the target." },
        new object[] { "wrong-resource-group", "Resource group 'rg-2' was not found in subscription 'sub-1': ResourceGroupNotFound — fix the AKS resource group on the target." },
        new object[] { "wrong-subscription", $"Azure does not know subscription 'sub-2', or application {Client} in tenant {Tenant} has no access to it: SubscriptionNotFound — fix the subscription id on the Azure account." }
    };

    [Theory]
    [MemberData(nameof(ArmRefusals))]
    public async Task ArmRefused_ScriptFailsWithOneDiagnosis_NamingTheFieldToFix(string mode, string cause)
    {
        if (OperatingSystem.IsWindows()) return;

        await using var azure = await FakeAzureServer.StartAsync(SecretApp with { MayListClusterCredentials = mode != "no-permission" });
        using var run = NativeRun(out var plugin);

        var context = ServicePrincipal(subscription: mode == "wrong-subscription" ? "sub-2" : "sub-1", cluster: mode == "wrong-cluster" ? "aks-2" : "aks-1", resourceGroup: mode == "wrong-resource-group" ? "rg-2" : "rg-1");

        await run.RunAsync(Script(Template.Context, context, azure, "\"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        Verdict(run).ShouldStartWith($"DIAGNOSIS: Squid's azure-aks plugin could not get the cluster's kubeconfig: {cause} (Azure Resource Manager said: ", Case.Sensitive, run.Diagnostics());
        Classify(run).ShouldBe(Verdict(run)["DIAGNOSIS: ".Length..]);
        azure.Of("api").ShouldBeEmpty();
        AssertNoSecretLeaked(run, Secret);
    }

    [Fact]
    public async Task ExpiredToken_ClusterClockAhead_IsRejected_AsUnauthorized()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var azure = await FakeAzureServer.StartAsync(SecretApp);
        azure.ApiServerClockSkew = TimeSpan.FromHours(2);
        using var run = NativeRun(out var plugin);

        await run.RunAsync(Script(Template.Context, ServicePrincipal(), azure, "\"$KUBECTL_EXE\" get --raw /api", plugin));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        azure.Of("api").ShouldAllBe(r => r.Verdict.StartsWith("rejected: token expired at"), azure.Describe());
        run.Stderr.ShouldContain("You must be logged in to the server", Case.Sensitive, run.Diagnostics());
    }

    [Fact]
    public async Task EntraIdUnreachable_PluginFails_SayingCheckTheNetwork_NotAMissingTool()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = NativeRun(out var plugin);
        var closedPort = $"http://127.0.0.1:{FakeEksApiServer.FreePort()}/";

        await run.RunAsync(RedirectAzure(Render(Template.Context, ServicePrincipal(), "true", plugin), closedPort, closedPort));

        run.ExitCode.ShouldNotBe(0, run.Diagnostics());
        Classify(run).ShouldStartWith($"Squid's azure-aks plugin could not get the cluster's kubeconfig: Squid could not reach Microsoft Entra ID at {closedPort}{Tenant}/oauth2/v2.0/token while signing in application {Client} in tenant {Tenant} for {closedPort.TrimEnd('/')}/.default: ");
        Classify(run).ShouldEndWith("Check that the Squid server can reach Azure (proxy, firewall, DNS).");
        run.Stderr.ShouldNotContain("not installed");
    }

    [Fact]
    public async Task EntraIdHangs_PluginGivesUpWithinItsTimeout_AndSaysSo()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var azure = await FakeAzureServer.StartAsync(SecretApp);
        azure.TokenDelay = TimeSpan.FromMinutes(5);
        var credentialFile = WriteCredentialFile(("AZURE_CLIENT_SECRET", Secret));

        try
        {
            var watch = Stopwatch.StartNew();
            var (exit, stdout, stderr) = await RunPluginAsync(new[] { "kube-credential", "--provider=azure-aks", $"--authority-host={azure.Url}", $"--tenant-id={Tenant}", $"--client-id={Client}", "--login=spn", $"--server-id={FakeAzureServer.DefaultServerId}" }, new() { ["SQUID_KUBE_CREDENTIAL_FILE"] = credentialFile }, TimeSpan.FromSeconds(90));

            exit.ShouldBe(1, stderr);
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60), "every Azure call is bounded by the plugin's 30 second HTTP timeout");
            stdout.ShouldBeEmpty();
            stderr.Trim().ShouldBe($"DIAGNOSIS: Squid's azure-aks credential plugin could not get a Kubernetes token: Squid could not reach Microsoft Entra ID at {azure.Url}{Tenant}/oauth2/v2.0/token while signing in application {Client} in tenant {Tenant} for {FakeAzureServer.DefaultServerId}/.default: The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing. Check that the Squid server can reach Azure (proxy, firewall, DNS).");
        }
        finally
        {
            File.Delete(credentialFile);
        }
    }

    [Theory]
    [InlineData(new[] { "kube-credential", "--provider=azure-aks", "--authority-host=https://login.microsoftonline.com/", "--tenant-id=t", "--client-id=c", "--login=spn" }, "DIAGNOSIS: Squid's azure-aks credential plugin could not get a Kubernetes token: --server-id is required.")]
    [InlineData(new[] { "kube-credential", "--provider=azure-aks", "--authority-host=https://login.microsoftonline.com/", "--tenant-id=t", "--client-id=c", "--login=interactive", "--server-id=s" }, "DIAGNOSIS: Squid's azure-aks credential plugin could not get a Kubernetes token: --login must be spn (client secret) or workloadidentity (federated token), not 'interactive'.")]
    [InlineData(new[] { "kube-credential", "--provider=azure-aks", "--authority-host=https://login.microsoftonline.com/", "--tenant-id=t", "--client-id=c", "--login=spn", "--server-id=s" }, "DIAGNOSIS: Squid's azure-aks credential plugin could not get a Kubernetes token: --login=spn signs in with AZURE_CLIENT_SECRET, but it was not passed to the credential plugin.")]
    [InlineData(new[] { "kube-cluster", "--provider=azure-aks", "--authority-host=https://login.microsoftonline.com/", "--tenant-id=t", "--client-id=c", "--login=spn" }, "DIAGNOSIS: Squid's azure-aks plugin could not get the cluster's kubeconfig: --kubeconfig is required.")]
    [InlineData(new[] { "kube-cluster", "--provider=azure-aks", "--kubeconfig=/tmp/never-written", "--authority-host=https://login.microsoftonline.com/", "--tenant-id=t", "--client-id=c", "--login=spn" }, "DIAGNOSIS: Squid's azure-aks plugin could not get the cluster's kubeconfig: --resource-manager is required.")]
    public async Task MalformedArguments_RealBinary_ExitsNonZeroWithOneDiagnosisLine(string[] args, string expected)
    {
        if (OperatingSystem.IsWindows()) return;

        var (exit, stdout, stderr) = await RunPluginAsync(args, new(), TimeSpan.FromSeconds(60));

        exit.ShouldBe(1);
        stdout.ShouldBeEmpty();
        stderr.Trim().ShouldBe(expected);
        File.Exists("/tmp/never-written").ShouldBeFalse();
    }

    // === Stability: parallel identities never cross-contaminate ===

    [Fact]
    public async Task ParallelTokens_ForDifferentApplications_EachCarriesItsOwnIdentity()
    {
        if (OperatingSystem.IsWindows()) return;

        var apps = Enumerable.Range(1, 8).Select(i => new FakeAzureServer.App(i % 2 == 0 ? Tenant : "tenant-odd", $"client-{i}", Secret: $"parallel-secret-{i}-{Guid.NewGuid():N}")).ToArray();
        await using var azure = await FakeAzureServer.StartAsync(apps);
        var files = apps.Select(a => WriteCredentialFile(("AZURE_CLIENT_SECRET", a.Secret))).ToArray();

        try
        {
            var runs = await Task.WhenAll(apps.Select((a, i) => RunPluginAsync(new[] { "kube-credential", "--provider=azure-aks", $"--authority-host={azure.Url}", $"--tenant-id={a.TenantId}", $"--client-id={a.ClientId}", "--login=spn", $"--server-id={FakeAzureServer.DefaultServerId}" }, new() { ["SQUID_KUBE_CREDENTIAL_FILE"] = files[i] }, TimeSpan.FromSeconds(120))));

            for (var i = 0; i < apps.Length; i++)
            {
                runs[i].ExitCode.ShouldBe(0, runs[i].Stderr);

                var token = JsonDocument.Parse(runs[i].Stdout).RootElement.GetProperty("status").GetProperty("token").GetString();
                var claims = JsonDocument.Parse(Convert.FromBase64String(PadBase64(token.Split('.')[1]))).RootElement;

                claims.GetProperty("appid").GetString().ShouldBe(apps[i].ClientId);
                claims.GetProperty("tid").GetString().ShouldBe(apps[i].TenantId);
                (await GetApiAsync(azure, token)).ShouldBe(HttpStatusCode.OK, azure.Describe());
            }
        }
        finally
        {
            foreach (var file in files) File.Delete(file);
        }
    }

    [Fact]
    public async Task ConsecutiveRuns_EachGetsItsOwnCredentialFile_AndNoneIsLeftBehind()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var azure = await FakeAzureServer.StartAsync(SecretApp);
        var credentialFiles = new List<string>();

        for (var i = 0; i < 2; i++)
        {
            using var run = NativeRun(out var plugin);

            await run.RunAsync(Script(Template.Context, ServicePrincipal(), azure, "echo \"CREDENTIAL-FILE=$KUBE_CREDENTIAL_FILE\" && \"$KUBECTL_EXE\" get --raw /api", plugin));

            run.ExitCode.ShouldBe(0, run.Diagnostics());
            credentialFiles.Add(run.Stdout.Split('\n').Single(l => l.StartsWith("CREDENTIAL-FILE="))["CREDENTIAL-FILE=".Length..]);
        }

        credentialFiles.Distinct().Count().ShouldBe(2);
        credentialFiles.ShouldAllBe(f => !File.Exists(f));
        LeakedFiles(Secret).ShouldBeEmpty();
    }

    // === Contexts ===

    private static ScriptContext ServicePrincipal(string tenant = Tenant, string client = Client, string subscription = "sub-1", string cluster = "aks-1", string resourceGroup = "rg-1") => Context(AccountType.AzureServicePrincipal, new AzureServicePrincipalCredentials { ClientId = client, TenantId = tenant, SubscriptionNumber = subscription, Key = Secret }, AksEndpoint(cluster, resourceGroup));

    private static ScriptContext Oidc(string federatedToken) => Context(AccountType.AzureOidc, new AzureOidcCredentials { ClientId = Client, TenantId = Tenant, SubscriptionNumber = "sub-1", Jwt = federatedToken }, AksEndpoint("aks-1", "rg-1"));

    private static KubernetesApiEndpointDto AksEndpoint(string cluster, string resourceGroup) => Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.AzureAks, providerConfig: new KubernetesApiAzureAksConfig { ClusterName = cluster, ResourceGroup = resourceGroup });

    private static string Script(Template template, ScriptContext context, FakeAzureServer azure, string userScript = "echo USER-SCRIPT-RAN", string credentialPlugin = null) => RedirectAzure(Render(template, context, userScript, credentialPlugin), azure.Url, azure.Url);

    // === Helpers ===

    /// <summary>Real kubectl, no Azure CLI or kubelogin, and the real squid-calamari behind a wrapper that records each argv.</summary>
    private static KubectlContextScriptHarness NativeRun(out string plugin)
    {
        var run = new KubectlContextScriptHarness();
        run.UseRealKubectl();
        run.HideTool("az");
        run.HideTool("kubelogin");

        plugin = Path.Combine(run.PluginDirectory, "squid-calamari-argv");
        File.WriteAllText(plugin, $"#!/bin/bash\nprintf 'plugin-argv %s\\n' \"$*\" >> \"$STUB_LOG\"\nexec '{RealPlugin}' \"$@\"\n");
        File.SetUnixFileMode(plugin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot) run.SetEnv("DOTNET_ROOT", dotnetRoot);

        return run;
    }

    private static string CopyKubeconfigThen(string command) => $"cp \"$KUBECONFIG\" \"$PWD/kubeconfig.copy\"; printf %s \"${{KUBECONFIG%/*}}\" > \"$PWD/kubeconfig.dir\"; if [ -n \"${{KUBE_CREDENTIAL_FILE:-}}\" ]; then cp \"$KUBE_CREDENTIAL_FILE\" \"$PWD/credential.copy\"; fi; {command}";

    private static IEnumerable<string> PluginArgv(KubectlContextScriptHarness run) => run.Calls.Where(c => c.StartsWith("plugin-argv ")).Select(c => c["plugin-argv ".Length..]);

    private static string SetupKubeconfig(KubectlContextScriptHarness run) => run.Stdout.Split('\n').Single(l => l.StartsWith("SQUID_KUBECONFIG="))["SQUID_KUBECONFIG=".Length..].Trim();

    private static string Verdict(KubectlContextScriptHarness run) => run.Stderr.Split('\n').FirstOrDefault(l => l.StartsWith("DIAGNOSIS: "));

    private static string Classify(KubectlContextScriptHarness run) => KubernetesConnectionFailureClassifier.Classify((run.Stdout + "\n" + run.Stderr).Split('\n'));

    private static Dictionary<string, string> ReadCredentialFile(string path) => File.ReadAllLines(path).Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => Encoding.UTF8.GetString(Convert.FromBase64String(l[(l.IndexOf('=') + 1)..])));

    private static string WriteCredentialFile(params (string Name, string Value)[] entries)
    {
        var path = Path.Combine(Path.GetTempPath(), $"kube-cred-test-{Guid.NewGuid():N}");
        File.WriteAllLines(path, entries.Select(e => $"{e.Name}={Convert.ToBase64String(Encoding.UTF8.GetBytes(e.Value))}"));

        return path;
    }

    private static string PadBase64(string value) => value.Replace('-', '+').Replace('_', '/').PadRight(value.Length + (4 - value.Length % 4) % 4, '=');

    private static async Task<HttpStatusCode> GetApiAsync(FakeAzureServer azure, string token)
    {
        using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, azure.ApiServerUrl + "/api");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);

        return (await http.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30))).StatusCode;
    }

    /// <summary>The secret appears in no argv, no output or log, and no file left in the work or temp directory.</summary>
    private static void AssertNoSecretLeaked(KubectlContextScriptHarness run, string secret, bool includeWorkDirectory = true)
    {
        AssertNotLeaked(run, secret, includeWorkDirectory);
        AssertNotLeaked(run, Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)), includeWorkDirectory);
    }

    // The secret as given, and as the base64 the script carries it in.
    private static void AssertNotLeaked(KubectlContextScriptHarness run, string secret, bool includeWorkDirectory)
    {
        PluginArgv(run).ShouldNotContain(a => a.Contains(secret));
        run.Calls.ShouldNotContain(c => c.Contains(secret), "no kubectl / az / plugin argv carries the secret");
        (run.Stdout + run.Stderr).ShouldNotContain(secret);
        LeakedFiles(secret, includeWorkDirectory ? run.WorkDirectory : null).ShouldBeEmpty();
    }

    private static List<string> LeakedFiles(string secret, string workDirectory = null)
    {
        var temp = new[] { "/tmp", Path.GetTempPath() }.Distinct().SelectMany(d => Directory.GetFiles(d).Where(f => Path.GetFileName(f).StartsWith("kube-cred-") || Path.GetFileName(f).StartsWith("kubectl-config-") || Path.GetFileName(f).StartsWith("cred-")));
        var work = workDirectory == null ? Enumerable.Empty<string>() : Directory.GetFiles(workDirectory, "*", SearchOption.AllDirectories).Where(f => !Path.GetFileName(f).StartsWith("script-") && Path.GetFileName(f) != "calls.log" && Path.GetFileName(f) != "credential.copy");

        return temp.Where(f => !Path.GetFileName(f).StartsWith("kube-cred-test-")).Concat(work).Where(f => SafeRead(f).Contains(secret)).ToList();
    }

    private static string SafeRead(string path)
    {
        try { return File.ReadAllText(path); } catch { return string.Empty; }
    }

    private sealed record ExecConfig(string Command, string[] Args, Dictionary<string, string> Env);

    /// <summary>The <c>exec</c> of the current context's user, read back by the real kubectl.</summary>
    private static ExecConfig KubeconfigExec(string kubeconfig, string writtenIn = null)
    {
        var (exit, json) = RunKubectlAsync(kubeconfig, "config", "view", "--raw", "-o", "json").GetAwaiter().GetResult();

        exit.ShouldBe(0, json);

        var root = JsonDocument.Parse(json).RootElement;
        var current = root.GetProperty("current-context").GetString();
        var userName = root.GetProperty("contexts").EnumerateArray().Single(c => c.GetProperty("name").GetString() == current).GetProperty("context").GetProperty("user").GetString();
        var exec = root.GetProperty("users").EnumerateArray().Single(u => u.GetProperty("name").GetString() == userName).GetProperty("user").GetProperty("exec");
        var args = exec.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(x => x.GetString()).ToArray() : Array.Empty<string>();
        var env = exec.TryGetProperty("env", out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString(), x => x.GetProperty("value").GetString()) : new Dictionary<string, string>();

        return new ExecConfig(ResolveExecCommand(writtenIn ?? Path.GetDirectoryName(Path.GetFullPath(kubeconfig))!, exec.GetProperty("command").GetString()), args, env);
    }

    /// <summary>
    /// The executable kubectl runs: recent kubectl stores a command under the kubeconfig's directory relative to it, and
    /// resolves a command containing a '/' against that directory again (a bare name is looked up on PATH).
    /// </summary>
    private static string ResolveExecCommand(string kubeconfigDirectory, string command) => command.Contains('/') && !Path.IsPathRooted(command) ? Path.GetFullPath(Path.Combine(kubeconfigDirectory, command)) : command;

    private static string CopiedKubeconfig(KubectlContextScriptHarness run) => Path.Combine(run.WorkDirectory, "kubeconfig.copy");

    private static string CopiedKubeconfigDirectory(KubectlContextScriptHarness run) => File.ReadAllText(Path.Combine(run.WorkDirectory, "kubeconfig.dir")).Trim();

    private static async Task<(int ExitCode, string Output)> RunKubectlAsync(string kubeconfig, params string[] args)
    {
        var kubectl = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':').Select(d => Path.Combine(d, "kubectl")).FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("these tests need a real kubectl on PATH");
        var (exit, stdout, stderr) = await RunAsync(kubectl, new[] { "--kubeconfig", kubeconfig }.Concat(args), new(), TimeSpan.FromSeconds(60));

        return (exit, stdout + stderr);
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunPluginAsync(IEnumerable<string> args, Dictionary<string, string> env, TimeSpan bound) => RunAsync(RealPlugin, args, env, bound);

    /// <summary>A process with a clean environment (PATH, HOME, DOTNET_ROOT and <paramref name="env"/> only).</summary>
    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(string file, IEnumerable<string> args, Dictionary<string, string> env, TimeSpan bound)
    {
        var startInfo = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };

        foreach (var arg in args) startInfo.ArgumentList.Add(arg);

        startInfo.Environment.Clear();
        startInfo.Environment["PATH"] = "/usr/bin:/bin";
        startInfo.Environment["HOME"] = Path.GetTempPath();

        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot) startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;

        foreach (var (key, value) in env) startInfo.Environment[key] = value;

        using var process = System.Diagnostics.Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync().WaitAsync(bound);
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{Path.GetFileName(file)} {string.Join(' ', startInfo.ArgumentList)} did not exit within {bound}");
        }

        return (process.ExitCode, await stdout, await stderr);
    }
}
