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

    [Theory]
    [InlineData("AzureServicePrincipal", "AzureCloud", false, Plugin)]
    [InlineData("AzureOidc", "AzureCloud", false, Plugin)]
    [InlineData("AzureServicePrincipal", "AzureChinaCloud", false, Plugin)]
    [InlineData("AzureOidc", "AzureChinaCloud", false, Plugin)]
    [InlineData("AzureServicePrincipal", "AzureUSGovernment", false, Plugin)]
    [InlineData("AzureOidc", "AzureUSGovernment", false, Plugin)]
    [InlineData("AzureServicePrincipal", "AzureCloud", true, null)]
    [InlineData("AzureOidc", "AzureCloud", true, null)]
    [InlineData("AzureServicePrincipal", "AzureGermanCloud", false, null)]
    [InlineData("AzureOidc", "MyAzureStack", false, null)]
    [InlineData("AzureServicePrincipal", "azurecloud", false, null)]
    [InlineData("AzureServicePrincipal", null, false, null)]
    [InlineData("AmazonWebServicesAccount", "AzureCloud", false, null)]
    [InlineData("GoogleCloudAccount", "AzureCloud", false, null)]
    [InlineData("Token", "AzureCloud", false, null)]
    [InlineData(null, "AzureCloud", false, null)]
    public void ForAzure_NativeOnlyForAzureAccounts_InACloudItSignsIn_WithoutAdminCredentials(string method, string cloud, bool admin, string expected)
    {
        KubernetesApiCredentialPlugin.ForAzure(method, cloud, admin, Plugin).ShouldBe(expected);
    }

    [Theory]
    [InlineData("AzureServicePrincipal")]
    [InlineData("AzureOidc")]
    public void ForAzure_NoPluginShipped_KeepsTheAzureCli(string method)
    {
        KubernetesApiCredentialPlugin.ForAzure(method, "AzureCloud", useAdminCredentials: false, pluginPath: null).ShouldBeNull();
    }

    [Theory]
    [InlineData(null, "AzureCloud")]
    [InlineData("", "AzureCloud")]
    [InlineData("AzureChinaCloud", "AzureChinaCloud")]
    [InlineData("AzureGermanCloud", "AzureGermanCloud")]
    public void AzureCloudName_IsAzureCloudNameVariable_ElseTheGlobalCloud(string variable, string expected)
    {
        KubernetesApiCredentialPlugin.AzureCloudName(name => name == "AZURE_CLOUD_NAME" ? variable : "unrelated").ShouldBe(expected);
    }

    [Fact]
    public void AzureCloudNameVariable_IsTheAzureCliOverrideOfAzCloudSet()
    {
        // The Azure CLI reads [cloud] name from AZURE_CLOUD_NAME; renaming this would stop honouring an operator's setting.
        KubernetesApiCredentialPlugin.AzureCloudNameVariable.ShouldBe("AZURE_CLOUD_NAME");
    }

    public static IEnumerable<object[]> GoogleCells() => new[]
    {
        new object[] { "GoogleCloudAccount", KubectlContextGcloudCliPathGoldenTests.ServiceAccountKey(), false, Plugin },
        new object[] { "GoogleCloudAccount", KubectlContextGcloudCliPathGoldenTests.ServiceAccountKey(tokenUri: "https://oauth2.europe-west3.rep.googleapis.com/token"), false, Plugin },
        new object[] { "GoogleCloudAccount", KubectlContextGcloudCliPathGoldenTests.ServiceAccountKey(), true, null },
        new object[] { "GoogleCloudAccount", KubectlContextGcloudCliPathGoldenTests.Key("external"), false, null },
        new object[] { "GoogleCloudAccount", KubectlContextGcloudCliPathGoldenTests.ServiceAccountKey().Replace("\"service_account\"", "\"external_account\""), false, null },
        new object[] { "GoogleCloudAccount", KubectlContextGcloudCliPathGoldenTests.Key("foreign-token-uri"), false, null },
        new object[] { "GoogleCloudAccount", KubectlContextGcloudCliPathGoldenTests.Key("universe"), false, null },
        new object[] { "GoogleCloudAccount", """{"type":"authorized_user","client_id":"c","client_secret":"s","refresh_token":"r"}""", false, null },
        new object[] { "GoogleCloudAccount", """{"type":"impersonated_service_account","service_account_impersonation_url":"https://iamcredentials.googleapis.com/x"}""", false, null },
        new object[] { "GoogleCloudAccount", "", false, null },
        new object[] { "GoogleCloudAccount", null, false, null },
        new object[] { "GoogleCloudAccount", "not json", false, null },
        new object[] { "AzureServicePrincipal", KubectlContextGcloudCliPathGoldenTests.ServiceAccountKey(), false, null },
        new object[] { "Token", KubectlContextGcloudCliPathGoldenTests.ServiceAccountKey(), false, null },
        new object[] { null, KubectlContextGcloudCliPathGoldenTests.ServiceAccountKey(), false, null }
    };

    [Theory]
    [MemberData(nameof(GoogleCells))]
    public void ForGoogle_NativeOnlyForAGoogleServiceAccountKey_OnAServerThatDoesNotTuneGcloud(string method, string jsonKey, bool gcloudConfigured, string expected)
    {
        KubernetesApiCredentialPlugin.ForGoogle(method, jsonKey, gcloudConfigured, Plugin).ShouldBe(expected);
    }

    [Fact]
    public void ForGoogle_NoPluginShipped_KeepsGcloud()
    {
        KubernetesApiCredentialPlugin.ForGoogle("GoogleCloudAccount", KubectlContextGcloudCliPathGoldenTests.ServiceAccountKey(), gcloudConnectionConfigured: false, pluginPath: null).ShouldBeNull();
    }

    [Fact]
    public void GcloudConnectionVariables_AreGcloudsOwn_AndPinned()
    {
        // gcloud reads these properties from the environment (CLOUDSDK_<SECTION>_<PROPERTY>); an operator who set one for the
        // gcloud path keeps it. Renaming or dropping one would silently move that server off gcloud.
        KubernetesApiCredentialPlugin.GcloudConnectionVariables.ShouldBe(new[] { "CLOUDSDK_API_ENDPOINT_OVERRIDES_CONTAINER", "CLOUDSDK_AUTH_TOKEN_HOST", "CLOUDSDK_CORE_UNIVERSE_DOMAIN", "CLOUDSDK_AUTH_IMPERSONATE_SERVICE_ACCOUNT", "CLOUDSDK_AUTH_ACCESS_TOKEN_FILE", "CLOUDSDK_PROXY_TYPE", "CLOUDSDK_PROXY_ADDRESS", "CLOUDSDK_PROXY_PORT", "CLOUDSDK_CORE_CUSTOM_CA_CERTS_FILE" });
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("CLOUDSDK_CONFIG", "/home/squid/.config/gcloud", false)]
    [InlineData("CLOUDSDK_PYTHON", "python3", false)]
    [InlineData("CLOUDSDK_AUTH_IMPERSONATE_SERVICE_ACCOUNT", "", false)]
    [InlineData("CLOUDSDK_API_ENDPOINT_OVERRIDES_CONTAINER", "https://container.private.googleapis.com/", true)]
    [InlineData("CLOUDSDK_AUTH_TOKEN_HOST", "https://oauth2.p.googleapis.com/token", true)]
    [InlineData("CLOUDSDK_CORE_UNIVERSE_DOMAIN", "s3nsapis.fr", true)]
    [InlineData("CLOUDSDK_AUTH_IMPERSONATE_SERVICE_ACCOUNT", "deployer@p.iam.gserviceaccount.com", true)]
    [InlineData("CLOUDSDK_AUTH_ACCESS_TOKEN_FILE", "/var/run/token", true)]
    [InlineData("CLOUDSDK_PROXY_TYPE", "http", true)]
    [InlineData("CLOUDSDK_PROXY_ADDRESS", "proxy.corp", true)]
    [InlineData("CLOUDSDK_PROXY_PORT", "3128", true)]
    [InlineData("CLOUDSDK_CORE_CUSTOM_CA_CERTS_FILE", "/etc/ssl/corp.pem", true)]
    public void GcloudConnectionConfigured_OnlyWhenTheEnvironmentSetsOneOfThem(string variable, string value, bool expected)
    {
        KubernetesApiCredentialPlugin.GcloudConnectionConfigured(name => name == variable ? value : null).ShouldBe(expected);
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
