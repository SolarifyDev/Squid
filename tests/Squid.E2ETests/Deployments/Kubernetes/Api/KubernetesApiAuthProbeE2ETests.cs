using System.Text.Json;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Kubernetes.Api;

/// <summary>
/// High fidelity: the production health-check probe and kubectl-context template run under real
/// bash + real kubectl against the Kind cluster. Proves the probe only passes when the cluster
/// accepted the credentials — the old <c>kubectl version</c> probe passed for an anonymous
/// kubeconfig because /version is public — and that the classifier names the real cause.
/// </summary>
public class KubernetesApiAuthProbeE2ETests : KubernetesApiE2ETestBase
{
    private readonly KubernetesApiContextScriptBuilder _builder = new();

    public KubernetesApiAuthProbeE2ETests(KindClusterFixture cluster) : base(cluster)
    {
    }

    [Fact]
    public async Task AnonymousKubeconfig_VersionIsPublic_ButNewProbeFailsAsAnonymous()
    {
        var kubeconfig = await WriteAnonymousKubeconfigAsync();

        try
        {
            var publicVersion = await ExecuteBashScriptAsync($"curl -sk -o /dev/null -w '%{{http_code}}' '{await GetClusterUrlAsync()}/version'");
            var newProbe = await ExecuteBashScriptAsync($"export KUBECONFIG='{kubeconfig}'\n{KubernetesApiHealthCheckStrategy.HealthCheckScript}");

            publicVersion.StdOut.Trim().ShouldBe("200", customMessage: $"precondition: the cluster serves /version to anonymous callers, which is why the old `kubectl version` probe could not detect missing credentials. Output: {publicVersion.StdErr}");
            newProbe.ExitCode.ShouldNotBe(0, customMessage: $"the authenticated probe must fail for an anonymous kubeconfig. Output: {newProbe.StdOut}{newProbe.StdErr}");
            KubernetesConnectionFailureClassifier.Classify(Lines(newProbe)).ShouldBe(KubernetesConnectionFailureClassifier.Anonymous, customMessage: newProbe.StdErr);
        }
        finally
        {
            File.Delete(kubeconfig);
        }
    }

    [Fact]
    public async Task InvalidToken_ProbeFails_ClassifiedAsUnauthorized()
    {
        var script = _builder.WrapWithContext(KubernetesApiHealthCheckStrategy.HealthCheckScript, TokenContext(await GetClusterUrlAsync(), "not-a-real-token"));

        var result = await ExecuteBashScriptAsync(script);

        result.ExitCode.ShouldNotBe(0, customMessage: result.StdOut);
        KubernetesConnectionFailureClassifier.Classify(Lines(result)).ShouldBe(KubernetesConnectionFailureClassifier.Unauthorized, customMessage: result.StdErr);
    }

    [Fact]
    public async Task ValidToken_ProbePasses_AndReportsTheServiceAccountIdentity()
    {
        var script = _builder.WrapWithContext(KubernetesApiHealthCheckStrategy.HealthCheckScript, TokenContext(await GetClusterUrlAsync(), await GetServiceAccountTokenAsync()));

        var result = await ExecuteBashScriptAsync(script);

        result.ExitCode.ShouldBe(0, customMessage: result.StdErr);
        result.StdOut.ShouldContain("Connecting to Kubernetes target 'kind-e2e'");
        result.StdOut.ShouldContain("Health check completed");
        await AssertIdentityReportedWhenSupportedAsync(result);
    }

    [Fact]
    public async Task PodServiceAccount_MountedTokenFile_AuthenticatesAgainstTheRealCluster()
    {
        var saDir = Path.Combine(Path.GetTempPath(), $"squid-e2e-sa-{Guid.NewGuid():N}");
        Directory.CreateDirectory(saDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(saDir, "token"), await GetServiceAccountTokenAsync());

            var endpoint = new EndpointContext { TargetName = "kind-e2e", EndpointJson = JsonSerializer.Serialize(new KubernetesApiEndpointDto { ClusterUrl = await GetClusterUrlAsync(), Namespace = "default", SkipTlsVerification = "True", UsePodServiceAccount = true }) };
            var script = _builder.WrapWithContext(KubernetesApiHealthCheckStrategy.HealthCheckScript, new ScriptContext { Endpoint = endpoint, Syntax = ScriptSyntax.Bash });

            var result = await ExecuteBashScriptAsync(script.Replace(ShellEscapeHelper.Base64Encode(KubernetesApiAuthentication.PodServiceAccountDirectory), ShellEscapeHelper.Base64Encode(saDir), StringComparison.Ordinal));

            result.ExitCode.ShouldBe(0, customMessage: result.StdErr);
            result.StdOut.ShouldContain("Health check completed");
            await AssertIdentityReportedWhenSupportedAsync(result);
        }
        finally
        {
            Directory.Delete(saDir, recursive: true);
        }
    }

    // A pod securityContext (runAsUser / fsGroup) mounts the token readable only by that user or group. The script must stop before kubectl and say who it runs as,
    // what the file looks like and how to fix it, instead of the misleading "does not exist" a bare -f test gives. Root reads every file, so this skips as root.
    [Theory]
    [InlineData(false)]   // the token itself is mode 000
    [InlineData(true)]    // its directory cannot be entered (the token then looks absent to -f)
    public async Task PodServiceAccount_TokenTheScriptCannotRead_FailsNamingTheAccountTheFileAndTheFix(bool closeDirectory)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return;

        var saDir = Path.Combine(Path.GetTempPath(), $"squid-e2e-sa-{Guid.NewGuid():N}");
        Directory.CreateDirectory(saDir);

        try
        {
            var token = Path.Combine(saDir, "token");
            await File.WriteAllTextAsync(token, "token-the-script-cannot-read");

            if (closeDirectory) File.SetUnixFileMode(saDir, UnixFileMode.UserWrite);
            else File.SetUnixFileMode(token, UnixFileMode.None);

            var endpoint = new EndpointContext { TargetName = "kind-e2e", EndpointJson = JsonSerializer.Serialize(new KubernetesApiEndpointDto { ClusterUrl = await GetClusterUrlAsync(), Namespace = "default", SkipTlsVerification = "True", UsePodServiceAccount = true }) };
            var script = _builder.WrapWithContext(KubernetesApiHealthCheckStrategy.HealthCheckScript, new ScriptContext { Endpoint = endpoint, Syntax = ScriptSyntax.Bash });

            var result = await ExecuteBashScriptAsync(script.Replace(ShellEscapeHelper.Base64Encode(KubernetesApiAuthentication.PodServiceAccountDirectory), ShellEscapeHelper.Base64Encode(saDir), StringComparison.Ordinal));

            result.ExitCode.ShouldNotBe(0, customMessage: "a token the script cannot read must fail the connection");
            result.StdErr.ShouldContain($"this script runs as {Environment.UserName} (uid ", customMessage: result.StdErr);
            result.StdErr.ShouldContain($"cannot read {saDir}/token", customMessage: result.StdErr);
            result.StdErr.ShouldContain("runAsUser or fsGroup", customMessage: result.StdErr);
            result.StdErr.ShouldContain("ScriptEnvironment:RunAsRunnerUser=false", customMessage: result.StdErr);
            result.StdErr.ShouldNotContain("does not exist", customMessage: result.StdErr);
            result.StdOut.ShouldNotContain("Health check completed");
        }
        finally
        {
            File.SetUnixFileMode(saDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(saDir, recursive: true);
        }
    }

    // `kubectl auth whoami` needs kubectl and the API server at 1.28+ (CI pins kubectl 1.31); on older
    // pairs the probe stays green and silently omits the identity line, which is also asserted.
    private async Task AssertIdentityReportedWhenSupportedAsync(ScriptResult result)
    {
        var supported = await ExecuteBashScriptAsync($"export KUBECONFIG='{Cluster.Kubeconfig}'\nkubectl auth whoami");

        if (supported.ExitCode == 0)
            result.StdOut.ShouldContain("Authenticated as: system:serviceaccount:kube-system:squid-e2e-admin");
        else
            result.StdOut.ShouldNotContain("Authenticated as:");
    }

    private static ScriptContext TokenContext(string clusterUrl, string token)
    {
        var endpoint = new EndpointContext { TargetName = "kind-e2e", EndpointJson = JsonSerializer.Serialize(new KubernetesApiEndpointDto { ClusterUrl = clusterUrl, Namespace = "default", SkipTlsVerification = "True" }) };
        endpoint.SetAccountData(AccountType.Token, DeploymentAccountCredentialsConverter.Serialize(new TokenCredentials { Token = token }), "account 'kind' (id 1, Token)");

        return new ScriptContext { Endpoint = endpoint, Syntax = ScriptSyntax.Bash };
    }

    private async Task<string> WriteAnonymousKubeconfigAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"squid-e2e-anon-{Guid.NewGuid():N}.yaml");
        var kubeconfig = $"""
            apiVersion: v1
            kind: Config
            clusters:
            - name: kind
              cluster:
                server: {await GetClusterUrlAsync()}
                insecure-skip-tls-verify: true
            users:
            - name: nobody
              user: {"{}"}
            contexts:
            - name: anon
              context:
                cluster: kind
                user: nobody
            current-context: anon
            """;

        await File.WriteAllTextAsync(path, kubeconfig);

        return path;
    }

    private static IEnumerable<string> Lines(ScriptResult result) => (result.StdOut + "\n" + result.StdErr).Split('\n');
}
