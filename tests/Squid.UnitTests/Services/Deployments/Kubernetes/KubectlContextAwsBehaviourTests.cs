using System.IO;
using System.Linq;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// The AWS branches of the kubectl-context templates under real bash with stub <c>kubectl</c> and
/// <c>aws</c> (see <see cref="KubectlContextScriptHarness"/>). `aws eks get-token` signs locally and
/// never contacts AWS, so a wrong key, cluster name, region or an unmapped IAM identity all surface
/// as the same kubectl 401; the diagnostics must tell them apart without failing a good run.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextAwsBehaviourTests
{
    private const string Unauthorized = "error: You must be logged in to the server (the server has asked for the client to provide credentials)";
    private const string Identity = "account 'ops' (id 5, AmazonWebServicesAccount)";

    private static readonly KubernetesApiAwsEksConfig Eks = new() { ClusterName = "prod", Region = "us-east-1" };

    private static ScriptContext StaticKeys(KubernetesApiAwsEksConfig eks = null, string clusterUrl = "https://k8s.example.com:6443") => Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = "AKIAIOSFODNN7EXAMPLE", SecretKey = "wJalrXUtnFEMI" }, Endpoint(clusterUrl: clusterUrl, providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: eks ?? Eks));

    // === Diagnostics: the verdict names the real cause ===

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_UnknownKey_VerdictSaysAwsDoesNotKnowTheKeyId_InTheRegionNorThePartition(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunHealthProbeAsync(native, ("STUB_STS_ERROR", "An error occurred (InvalidClientTokenId) when calling the GetCallerIdentity operation: The security token included in the request is invalid."));

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        Verdict(run).ShouldBe($"DIAGNOSIS: AWS does not recognize the access key ID of {Identity}: InvalidClientTokenId, and the aws partition's STS https://sts.us-east-1.amazonaws.com/ does not know it either. The key was deleted, deactivated or mistyped, or belongs to another AWS partition (aws, aws-cn, aws-us-gov). Enter an active access key of the aws partition (access key ****MPLE, a long-term key (AKIA); region us-east-1; STS https://sts.us-east-1.amazonaws.com/).");
        run.Calls.ShouldNotContain(c => c.StartsWith("aws eks describe-cluster") || c.Contains("kube-diagnose --query=cluster-endpoint"));
    }

    // Other refusals of the credentials keep their verdict.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_ExpiredToken_KeepsTheGeneralVerdict(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunHealthProbeAsync(native, ("STUB_STS_ERROR", "An error occurred (ExpiredToken) when calling the GetCallerIdentity operation: The security token included in the request is expired"));

        Verdict(run).ShouldBe($"DIAGNOSIS: AWS rejected the credentials of {Identity} (An error occurred (ExpiredToken) when calling the GetCallerIdentity operation: The security token included in the request is expired). The access key is wrong, inactive or deleted, or the secret key does not belong to it. Fix or rotate the keys.");
        run.Calls.Count(c => c.StartsWith("aws sts get-caller-identity") || c.Contains("caller-arn")).ShouldBe(1, "only InvalidClientTokenId is cross-checked with the partition");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_StsUnreachable_SaysCannotVerify_WithoutBlamingTheKeys(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunHealthProbeAsync(native, ("STUB_STS_ERROR", "Could not connect to the endpoint URL: \"https://sts.amazonaws.com/\""));

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        Verdict(run).ShouldBeNull(run.Diagnostics());
        run.Stderr.ShouldContain("AWS diagnostics: could not verify the credentials with AWS STS: Could not connect to the endpoint URL");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_ClusterNotInRegion_VerdictSaysFixNameOrRegion(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunHealthProbeAsync(native, ("STUB_EKS_ERROR", "An error occurred (ResourceNotFoundException) when calling the DescribeCluster operation: No cluster found for name: prod."));

        Verdict(run).ShouldBe("DIAGNOSIS: EKS cluster 'prod' was not found in region 'us-east-1' (checked as arn:aws:iam::111122223333:user/ci). The token is signed for that cluster name, so the cluster rejects it. Fix the EKS cluster name or region on the target.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_ClusterExistsElsewhere_VerdictNamesBothEndpoints(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunHealthProbeAsync(native, ("STUB_EKS_ENDPOINT", "https://OTHER.gr7.us-east-1.eks.amazonaws.com"));

        Verdict(run).ShouldBe("DIAGNOSIS: EKS cluster 'prod' in 'us-east-1' has endpoint https://OTHER.gr7.us-east-1.eks.amazonaws.com, but the target's Cluster URL is https://k8s.example.com:6443. The token is signed for 'prod', so a different cluster rejects it. Make the cluster name, region and Cluster URL refer to the same cluster.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_IdentityAndClusterFine_VerdictSaysAddAnAccessEntryForTheArn(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunHealthProbeAsync(native);

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        Verdict(run).ShouldBe($"DIAGNOSIS: AWS accepts the credentials of {Identity} (IAM identity arn:aws:iam::111122223333:user/ci) and EKS cluster 'prod' exists in 'us-east-1', but the cluster does not map that identity to a Kubernetes user. Add an EKS access entry for arn:aws:iam::111122223333:user/ci (aws eks create-access-entry --cluster-name prod --region us-east-1 --principal-arn arn:aws:iam::111122223333:user/ci, then associate an access policy) or map it in the aws-auth ConfigMap.");
        KubernetesConnectionFailureClassifier.Classify((run.Stdout + "\n" + run.Stderr).Split('\n')).ShouldBe(Verdict(run)["DIAGNOSIS: ".Length..]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_DescribeDenied_AssumedRole_VerdictIsConditional_AndNamesTheRoleArn(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunHealthProbeAsync(native, ("STUB_ARN", "arn:aws:sts::111122223333:assumed-role/deployer/squid-deploy"), ("STUB_EKS_ERROR", "An error occurred (AccessDeniedException) when calling the DescribeCluster operation: not authorized"));

        run.Stderr.ShouldContain("AWS diagnostics: cannot verify the cluster name and region: arn:aws:sts::111122223333:assumed-role/deployer/squid-deploy may not call eks:DescribeCluster (deployments do not need it).");
        Verdict(run).ShouldBe($"DIAGNOSIS: AWS accepts the credentials of {Identity} (IAM identity arn:aws:sts::111122223333:assumed-role/deployer/squid-deploy), but the cluster rejected the token. If the EKS cluster name 'prod' and region 'us-east-1' are right, arn:aws:iam::111122223333:role/deployer is not authorized in the cluster: add an EKS access entry for it (aws eks create-access-entry --cluster-name prod --region us-east-1 --principal-arn arn:aws:iam::111122223333:role/deployer, then associate an access policy) or map it in the aws-auth ConfigMap.");
    }

    // === Diagnostics never change a run's outcome ===

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Success_RunsNoDiagnostics(bool native)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = await RunHealthProbeAsync(native, apiError: null);

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.StartsWith("aws sts get-caller-identity") || c.Contains("kube-diagnose"));
    }

    [Fact]
    public async Task UserScriptFailsForAnotherReason_KeepsItsExitCode_AndSkipsAwsCalls()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();

        await run.RunAsync(Render(Template.Context, StaticKeys(), "exit 3"));

        run.ExitCode.ShouldBe(3, run.Diagnostics());
        run.Calls.ShouldContain(c => c.StartsWith("kubectl get --raw /api"), run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.StartsWith("aws sts get-caller-identity"));
        Verdict(run).ShouldBeNull();
    }

    [Fact]
    public async Task NonAwsAuthFailure_RunsNoAwsDiagnostics()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.SetEnv("STUB_API_ERROR", Unauthorized);

        await run.RunAsync(Render(Template.Context, Context(AccountType.Token, new TokenCredentials { Token = "t" }), KubernetesApiHealthCheckStrategy.HealthCheckScript));

        run.ExitCode.ShouldBe(1, run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.StartsWith("aws "));
    }

    // === Credentials: static keys alone, carried in the kubeconfig ===

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task StaticKeys_AmbientSessionTokenAndProfile_AreDropped_AndKubeconfigCarriesTheKeys(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        run.SetEnv("AWS_SESSION_TOKEN", "ambient-session");
        run.SetEnv("AWS_PROFILE", "ambient-profile");
        run.SetEnv("AWS_DEFAULT_PROFILE", "ambient-default");

        await run.RunAsync(Render(template, StaticKeys(), "aws sts get-caller-identity"));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        var setCredentials = run.Calls.Single(c => c.StartsWith("kubectl config set-credentials squid-user"));
        // The keys reach the kubeconfig, never kubectl's arguments (KubectlContextSecretArgvTests reads them back with real kubectl).
        setCredentials.ShouldContain("--exec-env=AWS_ACCESS_KEY_ID=__SQUID_SECRET_1__ --exec-env=AWS_SECRET_ACCESS_KEY=__SQUID_SECRET_2__ --exec-env=AWS_SESSION_TOKEN=");
        setCredentials.ShouldNotContain("AKIAIOSFODNN7EXAMPLE");
        setCredentials.ShouldNotContain("wJalrXUtnFEMI");
        setCredentials.ShouldNotContain("ambient");

        if (template == Template.Context)
            run.Calls.ShouldContain("aws-env AWS_SESSION_TOKEN=<unset> AWS_PROFILE=<unset> AWS_DEFAULT_PROFILE=<unset>", run.Diagnostics());
    }

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task EndpointRole_AssumedCredentials_AreWhatTheKubeconfigCarries(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        var eks = new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "us-east-1", AssumeRoleArn = "arn:aws:iam::1:role/deployer" };

        await run.RunAsync(Render(template, StaticKeys(eks)));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.ShouldContain(c => c.StartsWith("aws sts assume-role --role-arn arn:aws:iam::1:role/deployer"));
        run.Calls.Single(c => c.StartsWith("kubectl config set-credentials")).ShouldContain("--exec-env=AWS_ACCESS_KEY_ID=__SQUID_SECRET_1__ --exec-env=AWS_SECRET_ACCESS_KEY=__SQUID_SECRET_2__ --exec-env=AWS_SESSION_TOKEN=__SQUID_SECRET_3__");
    }

    [Fact]
    public async Task OidcSetup_WebIdentityTokenSurvivesForTheUserScript_InsideTheWorkDirectory()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        var context = Context(AccountType.AmazonWebServicesOidcAccount, new AwsOidcCredentials { RoleArn = "arn:aws:iam::1:role/oidc", WebIdentityToken = "jwt-token" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: Eks));

        await run.RunAsync(Render(Template.Setup, context));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        var setCredentials = run.Calls.Single(c => c.StartsWith("kubectl config set-credentials"));
        var tokenFile = setCredentials.Split(' ').Single(a => a.StartsWith("--exec-env=AWS_WEB_IDENTITY_TOKEN_FILE="))["--exec-env=AWS_WEB_IDENTITY_TOKEN_FILE=".Length..];

        var tokenInWorkDirectory = Path.Combine(run.WorkDirectory, Path.GetFileName(tokenFile));

        File.Exists(tokenInWorkDirectory).ShouldBeTrue("the token must live in the work directory, which is deleted after the step");
        File.ReadAllText(tokenInWorkDirectory).ShouldBe("jwt-token");
        setCredentials.ShouldContain("--exec-env=AWS_ROLE_ARN=arn:aws:iam::1:role/oidc");
    }

    // === Region ===

    [Theory]
    [InlineData(Template.Context)]
    [InlineData(Template.Setup)]
    public async Task BlankRegion_IsReadFromTheEksClusterUrl(Template template)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();

        await run.RunAsync(Render(template, StaticKeys(new KubernetesApiAwsEksConfig { ClusterName = "prod" }, "https://ABC123.gr7.ap-southeast-2.eks.amazonaws.com")));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("  EKS cluster: prod (region ap-southeast-2)\n  Region ap-southeast-2 is not set on the target; it was taken from the Cluster URL.");
        run.Calls.Single(c => c.StartsWith("kubectl config set-credentials")).ShouldContain("--exec-arg=--region --exec-arg=ap-southeast-2");
    }

    [Fact]
    public async Task TypedRegionDiffersFromClusterUrl_WarnsAndKeepsTheTypedRegion()
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();

        await run.RunAsync(Render(Template.Context, StaticKeys(new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "eu-west-1" }, "https://ABC123.gr7.us-east-1.eks.amazonaws.com")));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("  Warning: the target's region 'eu-west-1' differs from the region in the Cluster URL ('us-east-1'). The token is signed for 'eu-west-1'; if the cluster runs in 'us-east-1', fix the region on the target.");
        run.Calls.Single(c => c.StartsWith("kubectl config set-credentials")).ShouldContain("--exec-arg=--region --exec-arg=eu-west-1");
    }

    [Theory]
    [InlineData(null, "https://ABC.gr7.us-east-1.eks.amazonaws.com", "us-east-1", true)]
    [InlineData("", "https://abc.us-west-2.eks.amazonaws.com", "us-west-2", true)]
    [InlineData(" ", "https://k8s.example.com:6443", null, false)]
    [InlineData("eu-west-1", "https://k8s.example.com:6443", "eu-west-1", false)]
    [InlineData("us-east-1", "https://ABC.gr7.us-east-1.eks.amazonaws.com", "us-east-1", false)]
    [InlineData("eu-west-1", "https://ABC.gr7.us-east-1.eks.amazonaws.com", "eu-west-1", true)]
    [InlineData(null, null, null, false)]
    public void ResolveAwsRegion_TypedWins_BlankFallsBackToClusterUrl(string configured, string clusterUrl, string expectedRegion, bool expectNote)
    {
        var (region, note) = KubernetesApiAuthentication.ResolveAwsRegion(configured, clusterUrl);

        region.ShouldBe(expectedRegion);
        (note != null).ShouldBe(expectNote);
    }

    // pwsh is not available on every dev host, so the PowerShell template's AWS handling is pinned
    // statement by statement against what the executed bash tests above prove.
    [Theory]
    [InlineData("Remove-Item Env:AWS_SESSION_TOKEN, Env:AWS_PROFILE, Env:AWS_DEFAULT_PROFILE -ErrorAction SilentlyContinue")]
    [InlineData("$execArgs += Add-KubeconfigSecret \"--exec-env=AWS_ACCESS_KEY_ID=\" $env:AWS_ACCESS_KEY_ID\n                $execArgs += Add-KubeconfigSecret \"--exec-env=AWS_SECRET_ACCESS_KEY=\" $env:AWS_SECRET_ACCESS_KEY\n                $execArgs += Add-KubeconfigSecret \"--exec-env=AWS_SESSION_TOKEN=\" $env:AWS_SESSION_TOKEN")]
    [InlineData("$assumeArgs += @(\"--cli-input-json\", \"file://$assumeInput\")")]
    [InlineData("\"--exec-env=AWS_WEB_IDENTITY_TOKEN_FILE=$($env:AWS_WEB_IDENTITY_TOKEN_FILE)\", \"--exec-env=AWS_ROLE_ARN=$($env:AWS_ROLE_ARN)\"")]
    [InlineData("function Set-AwsExecCredentials([string[]]$ExtraArgs = @()) {\n        Invoke-EndpointRoleAssumption")]
    [InlineData("if ($awsRegionNote) { Write-Host \"  $awsRegionNote\" }")]
    // squid-calamari as the token plugin (KubectlContextNativeEksTokenTests runs the bash side for real).
    [InlineData("$kubeCredentialPlugin = B64D \"{{KubeCredentialPlugin}}\"")]
    [InlineData("$awsPluginArgs = @(\"--provider=aws-eks\", \"--cluster-name=$AWS_CLUSTER_NAME\", \"--region=$AWS_REGION\") + $script:awsRoleChain")]
    [InlineData("$execCommand = @(\"--exec-command=$kubeCredentialPlugin\", \"--exec-arg=kube-credential\") + @($awsPluginArgs | ForEach-Object { \"--exec-arg=$_\" })")]
    [InlineData("$execCommand = @(\"--exec-command=aws\", \"--exec-arg=eks\", \"--exec-arg=get-token\", \"--exec-arg=--cluster-name\", \"--exec-arg=$AWS_CLUSTER_NAME\", \"--exec-arg=--region\", \"--exec-arg=$AWS_REGION\") + $ExtraArgs")]
    [InlineData("$script:awsRoleChain += \"--assume-role-arn=$RoleArn\"\n            if ($Duration -ne \"\") { $script:awsRoleChain += \"--assume-role-duration-seconds=$Duration\" }")]
    [InlineData("$externalIdVar = \"SQUID_AWS_EXTERNAL_ID_$($script:awsRoleSecretVars.Count + 1)\"")]
    [InlineData("$script:awsRoleChain += \"--assume-role-external-id-env=$externalIdVar\"")]
    [InlineData("$execArgs += \"--exec-env=SQUID_KUBE_CREDENTIAL_FILE=$(Write-KubeCredentialFile)\"")]
    [InlineData("$names = @(\"AWS_ACCESS_KEY_ID\", \"AWS_SECRET_ACCESS_KEY\", \"AWS_SESSION_TOKEN\")\n        # The same credentials the AWS CLI path hands `aws eks get-token`: the web identity pair only for an OIDC account.\n        if ($env:AWS_WEB_IDENTITY_TOKEN_FILE) { $names += @(\"AWS_WEB_IDENTITY_TOKEN_FILE\", \"AWS_ROLE_ARN\") }\n        $names += $script:awsRoleSecretVars")]
    [InlineData("if ($value) { \"$name=$([Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($value)))\" }")]
    [InlineData("if (-not $IsWindows) { & chmod 600 $script:kubeCredentialFile }")]
    [InlineData("$gkeKeyFile, $awsWebIdentityFile, $credFile, $script:kubeCredentialFile)) {")]
    [InlineData("Invoke-AwsRoleAssumption $awsRoleArn $awsSessionDuration $awsExternalId \"aws sts assume-role failed\"")]
    [InlineData("Invoke-AwsRoleAssumption $awsEpRoleArn $awsEpSessionDuration $awsEpExternalId \"aws sts assume-role failed for endpoint role\"")]
    public void PowerShellTemplate_MirrorsTheBashAwsCredentialHandling(string statement)
    {
        Squid.Core.Services.Common.UtilService.GetEmbeddedScriptContent("KubectlContext.ps1").Replace("\r\n", "\n").ShouldContain(statement, customMessage: "drift detected — KubectlContext.ps1 must handle AWS credentials like KubectlContext.sh");
    }

    private static async Task<KubectlContextScriptHarness> RunHealthProbeAsync(bool native, params (string Key, string Value)[] stubs) => await RunHealthProbeAsync(native, Unauthorized, stubs);

    /// <param name="native">The server ships squid-calamari: it signs the token and answers the diagnostics, and no AWS CLI is installed.</param>
    private static async Task<KubectlContextScriptHarness> RunHealthProbeAsync(bool native, string apiError, params (string Key, string Value)[] stubs)
    {
        var run = new KubectlContextScriptHarness();
        var plugin = native ? run.InstallStubCredentialPlugin() : null;

        if (native) run.HideTool("aws");
        if (apiError != null) run.SetEnv("STUB_API_ERROR", apiError);

        foreach (var (key, value) in stubs)
            run.SetEnv(key, value);

        await run.RunAsync(Render(Template.Context, StaticKeys(), KubernetesApiHealthCheckStrategy.HealthCheckScript, plugin));

        if (native) run.Calls.ShouldNotContain(c => c.StartsWith("aws "), run.Diagnostics());

        return run;
    }

    private static string Verdict(KubectlContextScriptHarness run) => run.Stderr.Split('\n').SingleOrDefault(l => l.StartsWith("DIAGNOSIS: "));
}
