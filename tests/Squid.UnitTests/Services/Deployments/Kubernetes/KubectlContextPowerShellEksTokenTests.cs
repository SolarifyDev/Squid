using System.IO;
using System.Linq;
using System.Text;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// KubectlContext.ps1 executed under real pwsh with the stub kubectl / aws / squid-calamari (see
/// <see cref="KubectlContextScriptHarness"/>): the PowerShell twin of the bash EKS token wiring. Runs wherever pwsh is on
/// PATH (GitHub's Ubuntu runners have it); the drift pins in KubectlContextAwsBehaviourTests cover hosts without it.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubectlContextPowerShellEksTokenTests
{
    private const string Secret = "ps-static-secret/+=";

    private static ScriptContext PowerShell(ScriptContext context)
    {
        context.Syntax = ScriptSyntax.PowerShell;

        return context;
    }

    private static ScriptContext RoleAccount(KubernetesApiAwsEksConfig eks) => PowerShell(Context(AccountType.AmazonWebServicesRoleAccount, new AwsRoleCredentials { AccessKey = "AKIAPOWERSHELL1", SecretKey = Secret, RoleArn = "arn:aws:iam::111122223333:role/deployer", SessionDuration = "1800", ExternalId = "ps-external-id" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: eks)));

    private static readonly KubernetesApiAwsEksConfig EksWithEndpointRole = new() { ClusterName = "prod", Region = "us-east-1", AssumeRoleArn = "arn:aws:iam::444455556666:role/eks-admin", AssumeRoleExternalId = "ps-endpoint-external-id" };

    [Fact]
    public async Task Native_RoleAccountAndEndpointRole_PluginArgsChain_SecretsOnlyInTheCredentialFile()
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = new KubectlContextScriptHarness();
        var plugin = run.InstallStubCredentialPlugin();

        await run.RunPowerShellAsync(Render(Template.Context, RoleAccount(EksWithEndpointRole), "Copy-Item $script:kubeCredentialFile (Join-Path $PWD 'credential.copy')", plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.StartsWith("aws "));

        var setCredentials = run.Calls.Single(c => c.StartsWith("kubectl config set-credentials"));
        setCredentials.ShouldStartWith($"kubectl config set-credentials squid-user --exec-api-version=client.authentication.k8s.io/v1beta1 --exec-command={plugin} --exec-arg=kube-credential --exec-arg=--provider=aws-eks --exec-arg=--cluster-name=prod --exec-arg=--region=us-east-1 --exec-arg=--assume-role-arn=arn:aws:iam::111122223333:role/deployer --exec-arg=--assume-role-duration-seconds=1800 --exec-arg=--assume-role-external-id-env=SQUID_AWS_EXTERNAL_ID_1 --exec-arg=--assume-role-arn=arn:aws:iam::444455556666:role/eks-admin --exec-arg=--assume-role-external-id-env=SQUID_AWS_EXTERNAL_ID_2 --exec-env=SQUID_KUBE_CREDENTIAL_FILE=");

        var credentialFile = setCredentials[(setCredentials.IndexOf("--exec-env=SQUID_KUBE_CREDENTIAL_FILE=", StringComparison.Ordinal) + "--exec-env=SQUID_KUBE_CREDENTIAL_FILE=".Length)..].Trim();
        File.Exists(credentialFile).ShouldBeFalse("the script's finally block deletes the credential file");

        Decode(Path.Combine(run.WorkDirectory, "credential.copy")).ShouldBe(new Dictionary<string, string> { ["AWS_ACCESS_KEY_ID"] = "AKIAPOWERSHELL1", ["AWS_SECRET_ACCESS_KEY"] = Secret, ["SQUID_AWS_EXTERNAL_ID_1"] = "ps-external-id", ["SQUID_AWS_EXTERNAL_ID_2"] = "ps-endpoint-external-id" });
        string.Join("\n", run.Calls).ShouldNotContain(Secret);
        string.Join("\n", run.Calls).ShouldNotContain("ps-external-id");
        (run.Stdout + run.Stderr).ShouldNotContain(Secret);
        run.Stdout.ShouldContain($"  EKS token:   signed by Squid ({plugin} kube-credential)");
    }

    [Fact]
    public async Task Native_Oidc_CredentialFileCarriesTheWebIdentityPair()
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = new KubectlContextScriptHarness();
        var plugin = run.InstallStubCredentialPlugin();
        var context = PowerShell(Context(AccountType.AmazonWebServicesOidcAccount, new AwsOidcCredentials { RoleArn = "arn:aws:iam::1:role/oidc", WebIdentityToken = "ps-jwt" }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "cn-north-1" })));

        await run.RunPowerShellAsync(Render(Template.Context, context, "Copy-Item $script:kubeCredentialFile (Join-Path $PWD 'credential.copy')", plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.Single(c => c.StartsWith("kubectl config set-credentials")).ShouldContain("--exec-arg=--region=cn-north-1 --exec-env=SQUID_KUBE_CREDENTIAL_FILE=");

        var credentials = Decode(Path.Combine(run.WorkDirectory, "credential.copy"));
        credentials.Keys.ShouldBe(new[] { "AWS_WEB_IDENTITY_TOKEN_FILE", "AWS_ROLE_ARN" }, ignoreOrder: true);
        credentials["AWS_ROLE_ARN"].ShouldBe("arn:aws:iam::1:role/oidc");
    }

    [Fact]
    public async Task WithoutSquidCalamari_TheAwsCliPathIsUnchanged()
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = new KubectlContextScriptHarness();

        await run.RunPowerShellAsync(Render(Template.Context, RoleAccount(EksWithEndpointRole), "Write-Host done", credentialPlugin: null));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        // The external id reaches the AWS CLI through a 0600 --cli-input-json file, never on the command line.
        run.Calls.ShouldContain(c => c.StartsWith("aws sts assume-role --role-arn arn:aws:iam::111122223333:role/deployer --role-session-name squid-deploy --duration-seconds 1800 --cli-input-json file://"), run.Diagnostics());
        run.Calls.ShouldContain("aws-input {\"ExternalId\": \"ps-external-id\"}", run.Diagnostics());
        run.Calls.ShouldContain(c => c.StartsWith("aws sts assume-role --role-arn arn:aws:iam::444455556666:role/eks-admin --role-session-name squid-deploy --cli-input-json file://"), run.Diagnostics());
        run.Calls.ShouldContain("aws-input {\"ExternalId\": \"ps-endpoint-external-id\"}", run.Diagnostics());
        run.Calls.ShouldNotContain(c => c.Contains("--external-id"), run.Diagnostics());
        run.Calls.Single(c => c.StartsWith("kubectl config set-credentials")).ShouldBe("kubectl config set-credentials squid-user --exec-api-version=client.authentication.k8s.io/v1beta1 --exec-command=aws --exec-arg=eks --exec-arg=get-token --exec-arg=--cluster-name --exec-arg=prod --exec-arg=--region --exec-arg=us-east-1 --exec-env=AWS_ACCESS_KEY_ID=__SQUID_SECRET_1__ --exec-env=AWS_SECRET_ACCESS_KEY=__SQUID_SECRET_2__ --exec-env=AWS_SESSION_TOKEN=__SQUID_SECRET_3__");
        // "aws-env" lines record the AWS CLI's environment (how an assumed identity is normally handed on), not its arguments.
        run.Calls.Where(c => !c.StartsWith("aws-env ")).ShouldNotContain(c => c.Contains("assumed-secret") || c.Contains("assumed-session"), "the assumed role's keys reach the kubeconfig file, never an argument");
        run.Stdout.ShouldNotContain("EKS token:");
    }

    [Theory]
    [InlineData("AwsEc2InstanceRole")]
    [InlineData("us-iso-east-1")]
    public async Task PluginShipped_ButNotSignable_KeepsTheAwsCli(string reason)
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = new KubectlContextScriptHarness();
        var plugin = run.InstallStubCredentialPlugin();
        var eks = new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = reason == "us-iso-east-1" ? reason : "us-east-1", UseInstanceRole = reason == "AwsEc2InstanceRole" };
        var context = PowerShell(reason == "AwsEc2InstanceRole" ? Context(null, null, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: eks)) : Context(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = "AKIA1", SecretKey = Secret }, Endpoint(providerType: KubernetesApiEndpointProviderType.AwsEks, providerConfig: eks)));

        await run.RunPowerShellAsync(Render(Template.Context, context, "Write-Host done", plugin));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Calls.Single(c => c.StartsWith("kubectl config set-credentials")).ShouldContain("--exec-command=aws --exec-arg=eks --exec-arg=get-token");
    }

    private static Dictionary<string, string> Decode(string path) => File.ReadAllLines(path).Where(l => l.Contains('=')).ToDictionary(l => l[..l.IndexOf('=')], l => Encoding.UTF8.GetString(Convert.FromBase64String(l[(l.IndexOf('=') + 1)..])));
}
