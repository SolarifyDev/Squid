using System.IO;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Certificates;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// Drives the production health-check path end to end — <c>KubernetesApiHealthCheckStrategy</c> →
/// <c>TargetScriptRunner</c> → <c>EndpointContextBuilder</c> → <c>KubernetesApiEndpointVariableContributor</c>
/// → <c>LocalProcessExecutionStrategy</c> → <c>KubernetesApiScriptContextPreparer</c> →
/// <c>KubectlContext.sh</c> under real bash — with only the account store and the CLIs faked
/// (stub kubectl on PATH). Proves the UI detail starts with the precise cause for each failure.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubernetesApiHealthCheckRealStackTests : IDisposable
{
    private readonly KubectlContextScriptHarness _stubs = new();
    private readonly Mock<IDeploymentAccountDataProvider> _accounts = new();
    private readonly Mock<ICertificateDataProvider> _certificates = new();

    [Fact]
    public async Task EmptyToken_DetailStartsWithTheFieldAndAccountToFix()
    {
        if (OperatingSystem.IsWindows()) return;

        var result = await CheckAsync(new TokenCredentials { Token = "" });

        result.Healthy.ShouldBeFalse();
        result.Detail.ShouldStartWith("Cannot connect to Kubernetes target 'prod-eks': the token of account 'ops' (id 5, Token) is empty. Edit the account and paste a valid bearer (service account) token.", customMessage: result.Detail);
    }

    [Fact]
    public async Task ClusterRejectsCredentials_DetailStartsWithUnauthorizedCause_ThenRawOutput()
    {
        if (OperatingSystem.IsWindows()) return;

        _stubs.SetEnv("STUB_API_ERROR", "error: You must be logged in to the server (the server has asked for the client to provide credentials)");

        var result = await CheckAsync(new TokenCredentials { Token = "stale-token" });

        result.Healthy.ShouldBeFalse();
        result.Detail.ShouldStartWith(KubernetesConnectionFailureClassifier.Unauthorized, customMessage: result.Detail);
        result.Detail.ShouldContain("error: You must be logged in to the server (the server has asked for the client to provide credentials)");
    }

    [Fact]
    public async Task SecretInKubectlOutput_IsMaskedInTheDetail()
    {
        if (OperatingSystem.IsWindows()) return;

        _stubs.SetEnv("STUB_API_ERROR", "error: invalid bearer token super-secret-token-value");

        var result = await CheckAsync(new TokenCredentials { Token = "super-secret-token-value" });

        result.Healthy.ShouldBeFalse();
        result.Detail.ShouldNotContain("super-secret-token-value");
        result.Detail.ShouldContain(SensitiveValueMasker.MaskToken);
    }

    [Fact]
    public async Task AuthenticatedCluster_IsHealthy_AndReportsIdentity()
    {
        if (OperatingSystem.IsWindows()) return;

        _stubs.SetEnv("STUB_WHOAMI", "system:serviceaccount:squid:deployer");

        var result = await CheckAsync(new TokenCredentials { Token = "good" });

        result.Healthy.ShouldBeTrue(result.Detail);
        result.Detail.ShouldContain("Authenticated as: system:serviceaccount:squid:deployer");
        result.Detail.ShouldContain("Credentials: account 'ops' (id 5, Token)");
    }

    [Fact]
    public async Task AwsTokenRejected_DetailStartsWithTheAwsVerdict()
    {
        if (OperatingSystem.IsWindows()) return;

        _stubs.SetEnv("STUB_API_ERROR", "error: You must be logged in to the server (the server has asked for the client to provide credentials)");
        _stubs.SetEnv("STUB_EKS_ERROR", "An error occurred (ResourceNotFoundException) when calling the DescribeCluster operation: No cluster found for name: prod.");
        _accounts.Setup(a => a.GetAccountByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentAccount { Id = 5, Name = "ops", AccountType = AccountType.AmazonWebServicesAccount, Credentials = JsonSerializer.Serialize(new AwsCredentials { AccessKey = "AKIAIOSFODNN7EXAMPLE", SecretKey = "secret-key-value" }) });

        var machine = Target();
        var endpoint = JsonSerializer.Deserialize<KubernetesApiEndpointDto>(machine.Endpoint);
        endpoint.ProviderType = KubernetesApiEndpointProviderType.AwsEks;
        endpoint.ProviderConfig = JsonSerializer.Serialize(new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "us-east-1" });
        machine.Endpoint = JsonSerializer.Serialize(endpoint);

        var result = await BuildStrategy().CheckHealthAsync(machine, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        result.Healthy.ShouldBeFalse();
        result.Detail.ShouldStartWith("EKS cluster 'prod' was not found in region 'us-east-1' (checked as arn:aws:iam::111122223333:user/ci). The token is signed for that cluster name, so the cluster rejects it. Fix the EKS cluster name or region on the target.", customMessage: result.Detail);
        result.Detail.ShouldNotContain("secret-key-value");
    }

    [Fact]
    public async Task ReferencedAccountDeleted_DetailIsTheNamedConfigurationError()
    {
        _accounts.Setup(a => a.GetAccountByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync((DeploymentAccount)null);

        var result = await BuildStrategy().CheckHealthAsync(Target(), null, CancellationToken.None);

        result.Healthy.ShouldBeFalse();
        result.Detail.ShouldBe("Deployment target 'prod-eks' uses account 5, but that account no longer exists. Edit the target and select an existing account.");
    }

    [Fact]
    public async Task NoAuthenticationSelected_DetailIsTheNamedConfigurationError()
    {
        var machine = Target();
        machine.Endpoint = JsonSerializer.Serialize(new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "https://k8s.example.com:6443", Namespace = "default" });

        var result = await BuildStrategy().CheckHealthAsync(machine, null, CancellationToken.None);

        result.Healthy.ShouldBeFalse();
        result.Detail.ShouldStartWith("Kubernetes target 'prod-eks' has no authentication configured");
    }

    private async Task<HealthCheckResult> CheckAsync(TokenCredentials credentials)
    {
        _accounts.Setup(a => a.GetAccountByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentAccount { Id = 5, Name = "ops", AccountType = AccountType.Token, Credentials = JsonSerializer.Serialize(credentials) });

        return await BuildStrategy().CheckHealthAsync(Target(), null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
    }

    private KubernetesApiHealthCheckStrategy BuildStrategy()
    {
        var runner = new PathPrefixingProcessRunner(_stubs);
        var preparer = new KubernetesApiScriptContextPreparer(new KubernetesApiContextScriptBuilder(), runner);
        var strategy = new LocalProcessExecutionStrategy(Mock.Of<ICalamariPayloadBuilder>(), runner, preparer);

        var transport = new Mock<IDeploymentTransport>();
        transport.Setup(t => t.Variables).Returns(new KubernetesApiEndpointVariableContributor());
        transport.Setup(t => t.Strategy).Returns(strategy);

        var registry = new Mock<ITransportRegistry>();
        registry.Setup(r => r.Resolve(CommunicationStyle.KubernetesApi)).Returns(transport.Object);

        var scriptRunner = new TargetScriptRunner(new Lazy<ITransportRegistry>(() => registry.Object), new EndpointContextBuilder(_accounts.Object, _certificates.Object));

        return new KubernetesApiHealthCheckStrategy(scriptRunner);
    }

    private static Machine Target() => new()
    {
        Id = 1,
        Name = "prod-eks",
        Endpoint = JsonSerializer.Serialize(new KubernetesApiEndpointDto
        {
            CommunicationStyle = "KubernetesApi",
            ClusterUrl = "https://k8s.example.com:6443",
            Namespace = "default",
            ResourceReferences = new List<EndpointResourceReference> { new() { Type = EndpointResourceType.AuthenticationAccount, ResourceId = 5 } }
        })
    };

    /// <summary>The production runner, with the stub CLIs first on the child's PATH.</summary>
    private sealed class PathPrefixingProcessRunner(KubectlContextScriptHarness stubs) : ILocalProcessRunner
    {
        private readonly LocalProcessRunner _inner = new();

        public Task<ScriptExecutionResult> RunAsync(string executable, string arguments, string workDir, CancellationToken ct, TimeSpan? timeout = null, SensitiveValueMasker masker = null, Dictionary<string, string> environmentVariables = null, ScriptOutputSink outputSink = null)
        {
            var env = new Dictionary<string, string>(environmentVariables ?? new Dictionary<string, string>());

            foreach (var (key, value) in stubs.StubEnvironment)
                env[key] = value;

            return _inner.RunAsync(executable, arguments, workDir, ct, timeout, masker, env, outputSink);
        }
    }

    public void Dispose() => _stubs.Dispose();
}
