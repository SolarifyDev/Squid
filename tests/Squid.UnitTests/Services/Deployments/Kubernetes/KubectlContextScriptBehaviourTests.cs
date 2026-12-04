using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// Executes the real kubectl-context templates under bash (stub CLIs on PATH, see
/// <see cref="KubectlContextScriptHarness"/>). Every missing required input must stop the script
/// BEFORE kubectl / a cloud CLI is called, with one line that names the target, the field and the
/// account to fix. Both bash templates run every case, so the deploy wrapper and the non-shell
/// setup script cannot drift.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextScriptBehaviourTests
{
    private const string Prefix = "ERROR: Cannot connect to Kubernetes target 'prod-eks': ";

    private static readonly AzureServicePrincipalCredentials Azure = new() { ClientId = "client", TenantId = "tenant", SubscriptionNumber = "sub", Key = "secret" };
    private static readonly AzureOidcCredentials AzureOidc = new() { ClientId = "client", TenantId = "tenant", SubscriptionNumber = "sub", Jwt = "jwt" };
    private static readonly KubernetesApiAzureAksConfig Aks = new() { ClusterName = "aks", ResourceGroup = "rg" };
    private static readonly KubernetesApiGcpGkeConfig Gke = new() { ClusterName = "gke", Project = "proj", Zone = "us-central1-a" };
    private static readonly KubernetesApiAwsEksConfig Eks = new() { ClusterName = "prod", Region = "us-east-1" };

    public static IEnumerable<object[]> MissingInputCases()
    {
        foreach (var template in new[] { Template.Context, Template.Setup })
        foreach (var name in MissingInputs.Keys)
            yield return new object[] { name, template };
    }

    private static readonly Dictionary<string, (Func<ScriptContext> Context, string Message)> MissingInputs = new()
    {
        ["cluster-url"] = (() => Context(AccountType.Token, new TokenCredentials { Token = "t" }, Endpoint(clusterUrl: "")), "the Cluster URL is empty. Edit the target and enter the Kubernetes API server URL, for example https://my-cluster.example.com:6443."),
        ["token"] = (() => Context(AccountType.Token, new TokenCredentials { Token = "" }), "the token of account 'ops' (id 5, Token) is empty. Edit the account and paste a valid bearer (service account) token."),
        ["username"] = (() => Context(AccountType.UsernamePassword, new UsernamePasswordCredentials { Username = "", Password = "p" }), "the username of account 'ops' (id 5, UsernamePassword) is empty. Edit the account and enter the username."),
        ["password"] = (() => Context(AccountType.UsernamePassword, new UsernamePasswordCredentials { Username = "u", Password = "" }), "the password of account 'ops' (id 5, UsernamePassword) is empty. Edit the account and enter the password."),
        ["client-cert"] = (() => Context(AccountType.ClientCertificate, new ClientCertificateCredentials { ClientCertificateData = "", ClientCertificateKeyData = "k" }), "the client certificate of account 'ops' (id 5, ClientCertificate) is empty. Select a client certificate that contains the certificate PEM."),
        ["client-key"] = (() => Context(AccountType.ClientCertificate, new ClientCertificateCredentials { ClientCertificateData = "c", ClientCertificateKeyData = "" }), "the client certificate of account 'ops' (id 5, ClientCertificate) has no private key. Upload the certificate together with its private key (PEM with key, or PFX with its password)."),
        ["aws-access-key"] = (() => Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = "", SecretKey = "s" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: Eks)), "the Access Key ID of account 'ops' (id 5, AmazonWebServicesAccount) is empty. Edit the AWS account and enter the access key ID."),
        ["aws-secret-key"] = (() => Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = "AKIA1234", SecretKey = "" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: Eks)), "the Secret Access Key of account 'ops' (id 5, AmazonWebServicesAccount) is empty. Edit the AWS account and enter the secret access key."),
        ["aws-cluster"] = (() => Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = "a", SecretKey = "s" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: new KubernetesApiAwsEksConfig { Region = "us-east-1" })), "the EKS cluster name is empty. Edit the target and enter the EKS cluster name exactly as 'aws eks list-clusters' shows it."),
        ["aws-region"] = (() => Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = "a", SecretKey = "s" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: new KubernetesApiAwsEksConfig { ClusterName = "prod" })), "the AWS region is empty and the Cluster URL is not an EKS endpoint it can be read from. Edit the target and enter the region the EKS cluster runs in, for example us-east-1."),
        ["aws-role-arn"] = (() => Context(AccountType.AmazonWebServicesRoleAccount, new AwsRoleCredentials { AccessKey = "a", SecretKey = "s", RoleArn = "" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: Eks)), "the role ARN of account 'ops' (id 5, AmazonWebServicesRoleAccount) is empty. Edit the AWS role account and enter the ARN of the role to assume."),
        ["aws-oidc-role-arn"] = (() => Context(AccountType.AmazonWebServicesOidcAccount, new AwsOidcCredentials { RoleArn = "", WebIdentityToken = "jwt" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: Eks)), "the role ARN of account 'ops' (id 5, AmazonWebServicesOidcAccount) is empty. Edit the AWS OIDC account and enter the ARN of the role to assume."),
        ["aws-oidc-token"] = (() => Context(AccountType.AmazonWebServicesOidcAccount, new AwsOidcCredentials { RoleArn = "arn:aws:iam::1:role/r", WebIdentityToken = "" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: Eks)), "the web identity token of account 'ops' (id 5, AmazonWebServicesOidcAccount) is empty. Edit the AWS OIDC account and provide the OIDC token."),
        ["azure-client-id"] = (() => Context(AccountType.AzureServicePrincipal, new AzureServicePrincipalCredentials { ClientId = "", TenantId = "t", SubscriptionNumber = "s", Key = "k" }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.AzureAks, providerConfig: Aks)), "the Client (application) ID of account 'ops' (id 5, AzureServicePrincipal) is empty. Edit the Azure account and enter the application ID."),
        ["azure-tenant-id"] = (() => Context(AccountType.AzureServicePrincipal, new AzureServicePrincipalCredentials { ClientId = "c", TenantId = "", SubscriptionNumber = "s", Key = "k" }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.AzureAks, providerConfig: Aks)), "the Tenant ID of account 'ops' (id 5, AzureServicePrincipal) is empty. Edit the Azure account and enter the tenant (directory) ID."),
        ["azure-subscription"] = (() => Context(AccountType.AzureServicePrincipal, new AzureServicePrincipalCredentials { ClientId = "c", TenantId = "t", SubscriptionNumber = "", Key = "k" }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.AzureAks, providerConfig: Aks)), "the Subscription ID of account 'ops' (id 5, AzureServicePrincipal) is empty. Edit the Azure account and enter the subscription ID."),
        ["azure-secret"] = (() => Context(AccountType.AzureServicePrincipal, new AzureServicePrincipalCredentials { ClientId = "c", TenantId = "t", SubscriptionNumber = "s", Key = "" }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.AzureAks, providerConfig: Aks)), "the client secret of account 'ops' (id 5, AzureServicePrincipal) is empty. Edit the Azure account and enter the client secret."),
        ["aks-cluster"] = (() => Context(AccountType.AzureServicePrincipal, Azure, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.AzureAks, providerConfig: new KubernetesApiAzureAksConfig { ResourceGroup = "rg" })), "the AKS cluster name is empty. Edit the target and enter the AKS cluster name."),
        ["aks-resource-group"] = (() => Context(AccountType.AzureServicePrincipal, Azure, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.AzureAks, providerConfig: new KubernetesApiAzureAksConfig { ClusterName = "aks" })), "the AKS resource group is empty. Edit the target and enter the resource group of the AKS cluster."),
        ["azure-oidc-token"] = (() => Context(AccountType.AzureOidc, new AzureOidcCredentials { ClientId = "c", TenantId = "t", SubscriptionNumber = "s", Jwt = "" }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.AzureAks, providerConfig: Aks)), "the federated (OIDC) token of account 'ops' (id 5, AzureOidc) is empty. Edit the Azure OIDC account and provide the token."),
        ["gcp-key"] = (() => Context(AccountType.GoogleCloudAccount, new GcpCredentials { JsonKey = "" }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.GcpGke, providerConfig: Gke)), "the JSON key of account 'ops' (id 5, GoogleCloudAccount) is empty. Edit the Google Cloud account and upload the service account JSON key."),
        ["gke-cluster"] = (() => Context(AccountType.GoogleCloudAccount, new GcpCredentials { JsonKey = "{}" }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.GcpGke, providerConfig: new KubernetesApiGcpGkeConfig { Project = "p", Zone = "z" })), "the GKE cluster name is empty. Edit the target and enter the GKE cluster name."),
        ["gke-project"] = (() => Context(AccountType.GoogleCloudAccount, new GcpCredentials { JsonKey = "{}" }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.GcpGke, providerConfig: new KubernetesApiGcpGkeConfig { ClusterName = "c", Zone = "z" })), "the GKE project is empty. Edit the target and enter the Google Cloud project ID of the cluster."),
        ["gke-location"] = (() => Context(AccountType.GoogleCloudAccount, new GcpCredentials { JsonKey = "{}" }, Endpoint(clusterUrl: "", providerType: KubernetesApiEndpointProviderType.GcpGke, providerConfig: new KubernetesApiGcpGkeConfig { ClusterName = "c", Project = "p" })), "neither a GKE zone nor a region is set. Edit the target and enter the zone (zonal cluster) or region (regional cluster)."),
        ["unsupported-account"] = (() => Context(AccountType.SshKeyPair, new SshKeyPairCredentials { Username = "u" }), "the authentication method 'SshKeyPair' of account 'ops' (id 5, SshKeyPair) cannot be used for a Kubernetes target. Use a Token, Username/Password, Client Certificate, AWS, Azure or Google Cloud account, or the Pod Service Account.")
    };

    [Theory]
    [MemberData(nameof(MissingInputCases))]
    public async Task MissingInput_FailsBeforeAnyCredentialIsUsed_NamingTargetFieldAndAccount(string inputCase, Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        var (context, message) = MissingInputs[inputCase];
        using var run = new KubectlContextScriptHarness();

        await run.RunAsync(Render(template, context()));

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        run.Stderr.Split('\n').ShouldContain(Prefix + message, run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.StartsWith("kubectl config set-credentials") || c.StartsWith("aws ") || c.StartsWith("az ") || c.StartsWith("gcloud "), run.Diagnostics());
        run.Stdout.ShouldNotContain("USER-SCRIPT-RAN");
    }

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task PodServiceAccount_NotRunningInAPod_FailsWithPreciseReason(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        var missingDir = Path.Combine(run.WorkDirectory, "no-such-sa");

        await run.RunAsync(RedirectPodServiceAccount(Render(template, Context(null, null, Endpoint(usePodServiceAccount: true))), missingDir));

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        run.Stderr.Split('\n').ShouldContain($"{Prefix}the target uses the Pod Service Account, but {missingDir}/token does not exist, so Squid is not running in a Kubernetes pod with a mounted service account. Run Squid inside the cluster, or select an account on the target instead.", run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.StartsWith("kubectl config set "), run.Diagnostics());
    }

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task PodServiceAccount_EmptyToken_FailsWithPreciseReason(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        var saDir = CreateServiceAccountDir(run, token: "", withCa: false);

        await run.RunAsync(RedirectPodServiceAccount(Render(template, Context(null, null, Endpoint(usePodServiceAccount: true))), saDir));

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        run.Stderr.Split('\n').ShouldContain($"{Prefix}the target uses the Pod Service Account, but {saDir}/token is empty.", run.Diagnostics());
    }

    // A pod securityContext (runAsUser / fsGroup) can leave the token unreadable to the account scripts run as. Root reads everything, so these skip as root.
    [Theory]
    [InlineData(Template.Context, false)]
    [InlineData(Template.Context, true)]
    [InlineData(Template.Setup, false)]
    [InlineData(Template.Setup, true)]
    public async Task PodServiceAccount_TokenTheScriptCannotRead_FailsNamingTheAccountTheFileAndTheFix(Template template, bool closeDirectory)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return;

        using var run = new KubectlContextScriptHarness();
        var saDir = CreateServiceAccountDir(run, token: "pod-token", withCa: true);

        try
        {
            if (closeDirectory) File.SetUnixFileMode(saDir, UnixFileMode.UserWrite);
            else File.SetUnixFileMode(Path.Combine(saDir, "token"), UnixFileMode.None);

            await run.RunAsync(RedirectPodServiceAccount(Render(template, Context(null, null, Endpoint(usePodServiceAccount: true))), saDir));
        }
        finally
        {
            File.SetUnixFileMode(saDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        run.ExitCode.ShouldBe(1, run.Diagnostics());

        var line = run.Stderr.Split('\n').SingleOrDefault(l => l.StartsWith($"{Prefix}the target uses the Pod Service Account, but this script runs as {Environment.UserName} (uid ", StringComparison.Ordinal));

        line.ShouldNotBeNull(run.Diagnostics());
        line.ShouldContain($") and cannot read {saDir}/token [");
        line.ShouldContain(closeDirectory ? "Permission denied" : "----------", customMessage: "the bracket must show what the file looks like to the account");
        line.ShouldEndWith("The Squid server pod's securityContext (runAsUser or fsGroup) mounts the token readable only by that user or group. Remove runAsUser and fsGroup from the Squid server pod, set ScriptEnvironment:RunAsRunnerUser=false on the server, or select an account on the target instead.");
        run.Stderr.ShouldNotContain("does not exist");
        run.Calls.ShouldNotContain(c => c.StartsWith("kubectl config set "), run.Diagnostics());
        (run.Stdout + run.Stderr).ShouldNotContain("pod-token");
    }

    [Fact]
    public async Task PodServiceAccount_TokenTheScriptCannotRead_PowerShell_FailsNamingTheAccountTheFileAndTheFix()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess || FindPowerShell() == null) return;

        using var run = new KubectlContextScriptHarness();
        var saDir = CreateServiceAccountDir(run, token: "pod-token", withCa: true);
        var context = Context(null, null, Endpoint(usePodServiceAccount: true));
        context.Syntax = ScriptSyntax.PowerShell;

        File.SetUnixFileMode(Path.Combine(saDir, "token"), UnixFileMode.None);

        await run.RunPowerShellAsync(RedirectPodServiceAccount(Render(Template.Context, context), saDir));

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        run.Stderr.ShouldContain($"{Prefix}the target uses the Pod Service Account, but this script runs as {Environment.UserName} (uid ", customMessage: run.Diagnostics());
        run.Stderr.ShouldContain($") and cannot read {saDir}/token [", customMessage: run.Diagnostics());
        run.Stderr.ShouldContain("Remove runAsUser and fsGroup from the Squid server pod, set ScriptEnvironment:RunAsRunnerUser=false on the server, or select an account on the target instead.", customMessage: run.Diagnostics());
        run.Stderr.ShouldNotContain("does not exist");
        run.Calls.ShouldNotContain(c => c.StartsWith("kubectl config set "), run.Diagnostics());
    }

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task PodServiceAccount_InPod_UsesMountedTokenFileAndClusterCa(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        var saDir = CreateServiceAccountDir(run, token: "pod-token", withCa: true);

        await run.RunAsync(RedirectPodServiceAccount(Render(template, Context(null, null, Endpoint(usePodServiceAccount: true))), saDir));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.ShouldContain($"kubectl config set users.squid-user.tokenFile {saDir}/token", run.Diagnostics());
        run.Calls.ShouldContain($"kubectl config set-cluster squid-cluster --certificate-authority={saDir}/ca.crt", run.Diagnostics());
        run.Stdout.ShouldContain("  Credentials: the service account of the pod Squid runs in");
        (run.Stdout + run.Stderr).ShouldNotContain("pod-token");
    }

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task Token_PrintsNonSecretConnectionSummary_ThenSetsCredentials(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();

        await run.RunAsync(Render(template, Context(AccountType.Token, new TokenCredentials { Token = "very-secret-token" })));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("""
            Connecting to Kubernetes target 'prod-eks'
              Cluster URL: https://k8s.example.com:6443
              Auth method: Token
              Credentials: account 'ops' (id 5, Token)
              Namespace:   default
            """.Replace("\r\n", "\n"), customMessage: run.Diagnostics());
        (run.Stdout + run.Stderr).ShouldNotContain("very-secret-token");
        run.Calls.ShouldContain("kubectl config set-credentials squid-user --token=__SQUID_SECRET_1__");
    }

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task AwsStaticKeys_SummaryShowsClusterRegionAndKeySuffix_NeverTheSecret(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();

        await run.RunAsync(Render(template, Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = "AKIAIOSFODNN7EXAMPLE", SecretKey = "wJalrXUtnFEMI/K7MDENG" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: Eks))));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("  EKS cluster: prod (region us-east-1)");
        run.Stdout.ShouldContain("  Access key:  ****MPLE");
        (run.Stdout + run.Stderr).ShouldNotContain("wJalrXUtnFEMI");
        (run.Stdout + run.Stderr).ShouldNotContain("AKIAIOSFODNN7EXAMPLE");
    }

    [Fact]
    public async Task HealthProbe_RequiresAnAuthenticatedRequest_AndReportsIdentity()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.SetEnv("STUB_WHOAMI", "system:serviceaccount:squid:deployer");

        await run.RunAsync(Render(Template.Context, Context(AccountType.Token, new TokenCredentials { Token = "t" }), KubernetesApiHealthCheckStrategy.HealthCheckScript));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.ShouldContain("kubectl get --raw /api", run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.StartsWith("kubectl version"));
        run.Stdout.ShouldContain("Authenticated as: system:serviceaccount:squid:deployer");
    }

    [Fact]
    public async Task HealthProbe_WhoamiUnsupported_StillPassesSilently()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();

        await run.RunAsync(Render(Template.Context, Context(AccountType.Token, new TokenCredentials { Token = "t" }), KubernetesApiHealthCheckStrategy.HealthCheckScript));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldNotContain("Authenticated as");
        run.Stderr.ShouldNotContain("whoami");
    }

    [Fact]
    public async Task HealthProbe_Rejected_FailsWithKubectlOutput()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.SetEnv("STUB_API_ERROR", "error: You must be logged in to the server (the server has asked for the client to provide credentials)");

        await run.RunAsync(Render(Template.Context, Context(AccountType.Token, new TokenCredentials { Token = "t" }), KubernetesApiHealthCheckStrategy.HealthCheckScript));

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        run.Stderr.ShouldContain("error: You must be logged in to the server");
        run.Stdout.ShouldNotContain("Health check completed");
    }

    // === Parity (drift detectors) ===

    [Fact]
    public void SharedBlock_IsByteIdentical_InContextAndSetupTemplates()
    {
        var context = SharedBlock(UtilService.GetEmbeddedScriptContent("KubectlContext.sh"));
        var setup = SharedBlock(UtilService.GetEmbeddedScriptContent("KubectlContextSetup.sh"));

        context.ShouldNotBeNullOrWhiteSpace();
        setup.ShouldBe(context, "drift detected — KubectlContextSetup.sh's shared kubectl context block differs from KubectlContext.sh; copy the block between the '>>> shared' and '<<< shared' markers");
    }

    [Fact]
    public void EveryBashFailureMessage_ExistsVerbatim_InThePowerShellTemplate()
    {
        var bash = UtilService.GetEmbeddedScriptContent("KubectlContext.sh");
        var ps1 = UtilService.GetEmbeddedScriptContent("KubectlContext.ps1");

        var bashMessages = Regex.Matches(bash, "(?:fail_connect|require_input \"[^\"]*\") \"([^\"]+)\"").Select(m => m.Groups[1].Value).Where(m => m != "$2").Distinct().ToList();
        var ps1Messages = Regex.Matches(ps1, "(?:Fail-Connect|Require-Input (?:\"[^\"]*\"|\\S+)) \"([^\"]+)\"").Select(m => m.Groups[1].Value).Distinct().ToList();

        bashMessages.Count.ShouldBeGreaterThan(20);
        ps1Messages.ShouldBe(bashMessages, ignoreOrder: true, "drift detected — KubectlContext.ps1 must print the same failure messages as KubectlContext.sh");
        ps1.ShouldContain("[Console]::Error.WriteLine(\"ERROR: Cannot connect to Kubernetes target '$TARGET_NAME': $Message\")");
    }

    [Fact]
    public void PodServiceAccountDirectory_IsTheKubernetesMountPath()
    {
        KubernetesApiAuthentication.PodServiceAccountDirectory.ShouldBe("/var/run/secrets/kubernetes.io/serviceaccount");
    }

    private static string SharedBlock(string template)
    {
        var start = template.IndexOf("# >>> shared kubectl context", StringComparison.Ordinal);
        var end = template.IndexOf("# <<< shared kubectl context", StringComparison.Ordinal);

        return start < 0 || end < 0 ? null : template[start..end];
    }

    private static string CreateServiceAccountDir(KubectlContextScriptHarness run, string token, bool withCa)
    {
        var dir = Path.Combine(run.WorkDirectory, "serviceaccount");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "token"), token);

        if (withCa) File.WriteAllText(Path.Combine(dir, "ca.crt"), "-----BEGIN CERTIFICATE-----\nCA\n-----END CERTIFICATE-----");

        return dir;
    }
}
