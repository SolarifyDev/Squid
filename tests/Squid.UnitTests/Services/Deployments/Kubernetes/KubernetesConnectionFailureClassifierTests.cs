using Squid.Core.Services.DeploymentExecution.Kubernetes;
using C = Squid.Core.Services.DeploymentExecution.Kubernetes.KubernetesConnectionFailureClassifier;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

public class KubernetesConnectionFailureClassifierTests
{
    // Real kubectl output for each failure, as printed by kubectl 1.30+.
    [Theory]
    [InlineData("error: You must be logged in to the server (the server has asked for the client to provide credentials)", C.Unauthorized)]
    [InlineData("error: You must be logged in to the server (Unauthorized)", C.Unauthorized)]
    [InlineData("Error from server (Forbidden): forbidden: User \"system:anonymous\" cannot get path \"/api\"", C.Anonymous)]
    [InlineData("Please enter Username: error: EOF", C.Anonymous)] // older kubectl with no credentials prompts instead of sending a request
    [InlineData("Error from server (Forbidden): forbidden: User \"arn:aws:iam::1:user/ci\" cannot get path \"/api\"", C.Forbidden)]
    [InlineData("Error from server (Forbidden): pods is forbidden: User \"alice\" cannot list resource \"pods\"", C.Forbidden)]
    [InlineData("Unable to connect to the server: tls: failed to verify certificate: x509: certificate signed by unknown authority", C.TlsFailed)]
    [InlineData("Unable to connect to the server: x509: certificate is valid for 10.0.0.1, not 1.2.3.4", C.TlsFailed)]
    [InlineData("Unable to connect to the server: dial tcp: lookup k8s.invalid on 8.8.8.8:53: no such host", C.DnsFailed)]
    [InlineData("Unable to connect to the server: dial tcp 127.0.0.1:6443: connect: connection refused", C.ConnectionRefused)]
    [InlineData("The connection to the server 127.0.0.1:1 was refused - did you specify the right host or port?", C.ConnectionRefused)] // kubectl get --raw rewords a refusal
    [InlineData("Unable to connect to the server: dial tcp 10.1.1.1:443: i/o timeout", C.TimedOut)]
    [InlineData("Unable to connect to the server: net/http: TLS handshake timeout", C.TimedOut)]
    [InlineData("Unable to connect to the server: proxyconnect tcp: dial tcp: lookup proxy.corp: no such host", C.ProxyFailed)]
    [InlineData("Unable to connect to the server: Proxy Authentication Required", C.ProxyFailed)]
    public void Classify_KubectlOutput_StartsWithPlainLanguageCause(string kubectlOutput, string expected)
    {
        C.Classify(new[] { "Connecting to Kubernetes target 'prod'", kubectlOutput }).ShouldBe(expected);
    }

    [Fact]
    public void Classify_MissingCredentialPlugin_NamesTheMissingTool()
    {
        var line = "Unable to connect to the server: getting credentials: exec: executable aws not found";

        C.Classify(new[] { line }).ShouldBe(string.Format(C.CredentialPluginMissing, line));
    }

    [Fact]
    public void Classify_ScriptValidationError_IsItsOwnCause_WithoutTheErrorPrefix()
    {
        var output = new[] { "Connecting to Kubernetes target 'prod-eks'", "ERROR: Cannot connect to Kubernetes target 'prod-eks': the token of account 'ops' (id 5, Token) is empty. Edit the account and paste a valid bearer (service account) token." };

        C.Classify(output).ShouldBe("Cannot connect to Kubernetes target 'prod-eks': the token of account 'ops' (id 5, Token) is empty. Edit the account and paste a valid bearer (service account) token.");
    }

    [Fact]
    public void Classify_ProviderDiagnosis_WinsOverTheKubectlMessage()
    {
        var output = new[] { "error: You must be logged in to the server (the server has asked for the client to provide credentials)", "DIAGNOSIS: EKS cluster 'prod' was not found in region 'us-east-1'." };

        C.Classify(output).ShouldBe("EKS cluster 'prod' was not found in region 'us-east-1'.");
    }

    [Theory]
    [InlineData("something unexpected happened")]
    [InlineData("")]
    public void Classify_UnknownOutput_ReturnsNull(string line)
    {
        C.Classify(new[] { line }).ShouldBeNull();
        C.Classify(null).ShouldBeNull();
    }
}
