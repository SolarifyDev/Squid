using Squid.Core.Services.DeploymentExecution.Exceptions;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

public class KubernetesApiHealthCheckStrategyTests
{
    private readonly Mock<ITargetScriptRunner> _scriptRunner = new();
    private readonly KubernetesApiHealthCheckStrategy _strategy;

    public KubernetesApiHealthCheckStrategyTests()
    {
        _scriptRunner.Setup(r => r.RunAsync(It.IsAny<Machine>(), It.IsAny<string>(), It.IsAny<ScriptSyntax>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScriptExecutionResult { Success = true, ExitCode = 0, LogLines = new() { "kubectl version ok" } });

        _strategy = new KubernetesApiHealthCheckStrategy(_scriptRunner.Object);
    }

    // ========================================================================
    // CheckHealthAsync — endpoint parsing
    // ========================================================================

    [Fact]
    public async Task CheckHealth_EmptyClusterUrl_ReturnsUnhealthy()
    {
        var machine = new Machine
        {
            Id = 1, Name = "no-cluster-url",
            Endpoint = JsonSerializer.Serialize(new { CommunicationStyle = "KubernetesApi" })
        };

        var result = await _strategy.CheckHealthAsync(machine, null, CancellationToken.None);

        result.Healthy.ShouldBeFalse();
        result.Detail.ShouldBe("Kubernetes target 'no-cluster-url' has no Cluster URL (ClusterUrl is empty). Edit the target and enter the Kubernetes API server URL.");
        _scriptRunner.Verify(r => r.RunAsync(It.IsAny<Machine>(), It.IsAny<string>(), It.IsAny<ScriptSyntax>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(Squid.Message.Enums.KubernetesApiEndpointProviderType.AzureAks)]
    [InlineData(Squid.Message.Enums.KubernetesApiEndpointProviderType.GcpGke)]
    public async Task CheckHealth_AksOrGke_WithoutClusterUrl_StillProbes_TheProviderSuppliesIt(Squid.Message.Enums.KubernetesApiEndpointProviderType providerType)
    {
        var machine = new Machine { Id = 1, Name = "cloud", Endpoint = JsonSerializer.Serialize(new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "", ProviderType = providerType }) };

        var result = await _strategy.CheckHealthAsync(machine, null, CancellationToken.None);

        result.Healthy.ShouldBeTrue(result.Detail);
        _scriptRunner.Verify(r => r.RunAsync(machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CheckHealth_Eks_WithoutClusterUrl_IsStillRejected()
    {
        var machine = new Machine { Id = 1, Name = "eks", Endpoint = JsonSerializer.Serialize(new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "", ProviderType = Squid.Message.Enums.KubernetesApiEndpointProviderType.AwsEks }) };

        var result = await _strategy.CheckHealthAsync(machine, null, CancellationToken.None);

        result.Healthy.ShouldBeFalse();
        result.Detail.ShouldContain("has no Cluster URL");
    }

    [Fact]
    public async Task CheckHealth_InvalidEndpointJson_ReturnsUnhealthy()
    {
        var machine = new Machine { Id = 1, Name = "bad-json", Endpoint = "not-json" };

        var result = await _strategy.CheckHealthAsync(machine, null, CancellationToken.None);

        result.Healthy.ShouldBeFalse();
        result.Detail.ShouldContain("Failed to parse endpoint JSON");
    }

    // ========================================================================
    // CheckHealthAsync — delegates to ITargetScriptRunner
    // ========================================================================

    [Fact]
    public async Task CheckHealth_ValidEndpoint_DelegatesToScriptRunner()
    {
        var machine = MakeValidMachine();

        var result = await _strategy.CheckHealthAsync(machine, null, CancellationToken.None);

        result.Healthy.ShouldBeTrue();
        _scriptRunner.Verify(r => r.RunAsync(machine, It.Is<string>(s => s.Contains("get --raw /api") && !s.Contains("kubectl version")), ScriptSyntax.Bash, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CheckHealth_ScriptFails_ReturnsUnhealthy()
    {
        _scriptRunner.Setup(r => r.RunAsync(It.IsAny<Machine>(), It.IsAny<string>(), It.IsAny<ScriptSyntax>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScriptExecutionResult { Success = false, ExitCode = 1, LogLines = new() { "connection refused" } });

        var machine = MakeValidMachine();

        var result = await _strategy.CheckHealthAsync(machine, null, CancellationToken.None);

        result.Healthy.ShouldBeFalse();
        result.Detail.ShouldStartWith(KubernetesConnectionFailureClassifier.ConnectionRefused);
        result.Detail.ShouldContain("Health check failed (exit code 1)");
        result.Detail.ShouldContain("connection refused");
    }

    [Fact]
    public async Task CheckHealth_ScriptFailsWithUnknownOutput_KeepsRawDetail()
    {
        _scriptRunner.Setup(r => r.RunAsync(It.IsAny<Machine>(), It.IsAny<string>(), It.IsAny<ScriptSyntax>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScriptExecutionResult { Success = false, ExitCode = 2, LogLines = new() { "something odd" } });

        var result = await _strategy.CheckHealthAsync(MakeValidMachine(), null, CancellationToken.None);

        result.Detail.ShouldStartWith("Health check failed (exit code 2)");
    }

    [Fact]
    public async Task CheckHealth_StderrOnlyCause_IsClassified()
    {
        _scriptRunner.Setup(r => r.RunAsync(It.IsAny<Machine>(), It.IsAny<string>(), It.IsAny<ScriptSyntax>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScriptExecutionResult { Success = false, ExitCode = 1, LogLines = new() { "Connecting to Kubernetes target 'k8s-api-test'" }, StderrLines = new() { "Error from server (Forbidden): forbidden: User \"ci\" cannot get path \"/api\"" } });

        var result = await _strategy.CheckHealthAsync(MakeValidMachine(), null, CancellationToken.None);

        result.Detail.ShouldStartWith(KubernetesConnectionFailureClassifier.Forbidden);
    }

    [Fact]
    public async Task CheckHealth_TargetConfigurationError_IsTheWholeDetail_WithoutGenericPrefix()
    {
        _scriptRunner.Setup(r => r.RunAsync(It.IsAny<Machine>(), It.IsAny<string>(), It.IsAny<ScriptSyntax>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new EndpointAccountNotFoundException("k8s-api-test", 7));

        var result = await _strategy.CheckHealthAsync(MakeValidMachine(), null, CancellationToken.None);

        result.Detail.ShouldBe("Deployment target 'k8s-api-test' uses account 7, but that account no longer exists. Edit the target and select an existing account.");
    }

    [Fact]
    public async Task CheckHealth_ScriptThrows_ReturnsError()
    {
        _scriptRunner.Setup(r => r.RunAsync(It.IsAny<Machine>(), It.IsAny<string>(), It.IsAny<ScriptSyntax>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("transport not found"));

        var machine = MakeValidMachine();

        var result = await _strategy.CheckHealthAsync(machine, null, CancellationToken.None);

        result.Healthy.ShouldBeFalse();
        result.Detail.ShouldContain("transport not found");
    }

    private static Machine MakeValidMachine() => new()
    {
        Id = 1,
        Name = "k8s-api-test",
        Endpoint = JsonSerializer.Serialize(new KubernetesApiEndpointDto
        {
            CommunicationStyle = "KubernetesApi",
            ClusterUrl = "https://k8s.example.com:6443"
        })
    };
}
