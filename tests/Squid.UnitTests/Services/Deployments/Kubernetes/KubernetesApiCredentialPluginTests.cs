using System.IO;
using Squid.Core.Services.DeploymentExecution.Kubernetes;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>When the kubectl-context script makes squid-calamari the EKS token plugin, and when it keeps the AWS CLI.</summary>
public class KubernetesApiCredentialPluginTests
{
    private const string Plugin = "/squid/bin/squid-calamari";

    [Theory]
    [InlineData("AmazonWebServicesAccount", "us-east-1", Plugin)]
    [InlineData("AmazonWebServicesRoleAccount", "eu-west-1", Plugin)]
    [InlineData("AmazonWebServicesOidcAccount", "ap-southeast-2", Plugin)]
    [InlineData("AmazonWebServicesAccount", "cn-north-1", Plugin)]
    [InlineData("AmazonWebServicesAccount", "us-gov-west-1", Plugin)]
    [InlineData("AwsEc2InstanceRole", "us-east-1", null)]
    [InlineData("AmazonWebServicesAccount", "us-iso-east-1", null)]
    [InlineData("AmazonWebServicesAccount", null, null)]
    [InlineData("Token", "us-east-1", null)]
    [InlineData("AzureServicePrincipal", "us-east-1", null)]
    [InlineData("GoogleCloudAccount", "us-east-1", null)]
    [InlineData(null, "us-east-1", null)]
    public void ForAws_NativeOnlyForTheAccountTypesAndPartitionsItSignsFor(string method, string region, string expected)
    {
        KubernetesApiCredentialPlugin.ForAws(method, region, Plugin).ShouldBe(expected);
    }

    [Theory]
    [InlineData("AmazonWebServicesAccount")]
    [InlineData("AmazonWebServicesRoleAccount")]
    [InlineData("AmazonWebServicesOidcAccount")]
    public void ForAws_NoPluginShipped_KeepsTheAwsCli(string method)
    {
        KubernetesApiCredentialPlugin.ForAws(method, "us-east-1", pluginPath: null).ShouldBeNull();
    }

    [Fact]
    public void BundledPath_IsWhereTheApiImageCopiesSquidCalamari()
    {
        // Dockerfile.Api publishes squid-calamari to /calamari and copies it to /squid/bin/ in the runtime image.
        KubernetesApiCredentialPlugin.BundledPath.ShouldBe("/squid/bin/squid-calamari");

        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot(), "Dockerfile.Api"));

        dockerfile.ShouldContain("COPY --from=build /calamari/ /squid/bin/");
        dockerfile.ShouldContain("chmod +x /calamari/squid-calamari");
    }

    [Fact]
    public void FindBundled_IsNullWhenTheServerHasNoSquidCalamari()
    {
        if (File.Exists(KubernetesApiCredentialPlugin.BundledPath)) return;

        KubernetesApiCredentialPlugin.FindBundled().ShouldBeNull();
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Squid.sln"))) directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Squid.sln not found above the test output directory");
    }

    [Theory]
    [InlineData("/tmp")]
    [InlineData("/web")]
    [InlineData("/app")]
    public void BundledPath_IsNeverInsideADirectoryAKubeconfigIsWrittenTo(string kubeconfigDirectory)
    {
        // Recent kubectl stores an exec command under the kubeconfig's directory relative to it, and one in that very
        // directory as a bare name that it then looks up on PATH: the plugin must stay outside every such directory.
        Path.GetRelativePath(kubeconfigDirectory, KubernetesApiCredentialPlugin.BundledPath).ShouldStartWith("..");
    }
}
