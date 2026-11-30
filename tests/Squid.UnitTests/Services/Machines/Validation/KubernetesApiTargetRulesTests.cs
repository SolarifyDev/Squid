using System.Linq;
using System.Text.Json;
using Squid.Core.Services.Machines.Validation;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.UnitTests.Services.Machines.Validation;

public class KubernetesApiTargetRulesTests
{
    private static KubernetesApiEndpointDto Endpoint(KubernetesApiEndpointProviderType type, object config, string clusterUrl = "https://kube.example:6443") => new() { ClusterUrl = clusterUrl, ProviderType = type, ProviderConfig = config == null ? null : JsonSerializer.Serialize(config) };

    private static string[] Fields(IEnumerable<FluentValidation.Results.ValidationFailure> failures) => failures.Select(f => f.PropertyName).ToArray();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("kube.example:6443")]
    [InlineData("ftp://kube.example")]
    public void ClusterUrl_MissingOrNotHttp_IsRejected(string url)
    {
        Fields(KubernetesApiTargetRules.CheckClusterUrl(url, KubernetesApiEndpointProviderType.None)).ShouldBe(new[] { "ClusterUrl" });
    }

    [Theory]
    [InlineData(KubernetesApiEndpointProviderType.AzureAks, 0)]
    [InlineData(KubernetesApiEndpointProviderType.GcpGke, 0)]
    [InlineData(KubernetesApiEndpointProviderType.AwsEks, 1)]
    [InlineData(KubernetesApiEndpointProviderType.None, 1)]
    public void ClusterUrl_LeftOut_IsAllowedOnlyForAksAndGke(KubernetesApiEndpointProviderType type, int expectedFailures)
    {
        KubernetesApiTargetRules.CheckClusterUrl(null, type).Count().ShouldBe(expectedFailures);
    }

    [Fact]
    public void ClusterUrl_GivenOnAks_IsStillCheckedForFormat()
    {
        Fields(KubernetesApiTargetRules.CheckClusterUrl("kube.example", KubernetesApiEndpointProviderType.AzureAks)).ShouldBe(new[] { "ClusterUrl" });
    }

    [Theory]
    [InlineData(KubernetesApiEndpointProviderType.AzureAks, AccountType.AzureServicePrincipal, 0)]
    [InlineData(KubernetesApiEndpointProviderType.AzureAks, AccountType.AzureOidc, 0)]
    [InlineData(KubernetesApiEndpointProviderType.GcpGke, AccountType.GoogleCloudAccount, 0)]
    [InlineData(KubernetesApiEndpointProviderType.AzureAks, AccountType.Token, 1)]       // a token logs in directly: kubectl needs the URL
    [InlineData(KubernetesApiEndpointProviderType.GcpGke, AccountType.ClientCertificate, 1)]
    [InlineData(KubernetesApiEndpointProviderType.AzureAks, null, 1)]
    public void ClusterUrl_LeftOutOnAksOrGke_NeedsTheCloudsOwnAccount(KubernetesApiEndpointProviderType type, AccountType? accountType, int expectedFailures)
    {
        KubernetesApiTargetRules.CheckClusterUrlSupplier(null, type, accountType).Count().ShouldBe(expectedFailures);
    }

    [Fact]
    public void ClusterUrlSupplier_IsNotAskedWhenTheUrlIsGiven()
    {
        KubernetesApiTargetRules.CheckClusterUrlSupplier("https://aks.example", KubernetesApiEndpointProviderType.AzureAks, AccountType.Token).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("https://kube.example:6443")]
    [InlineData("http://10.0.0.1:8080")]
    public void ClusterUrl_Http_IsAccepted(string url)
    {
        KubernetesApiTargetRules.CheckClusterUrl(url, KubernetesApiEndpointProviderType.None).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(AccountType.Token, KubernetesApiEndpointProviderType.None)]
    [InlineData(AccountType.UsernamePassword, KubernetesApiEndpointProviderType.AzureAks)]
    [InlineData(AccountType.ClientCertificate, KubernetesApiEndpointProviderType.GcpGke)]
    [InlineData(AccountType.Token, KubernetesApiEndpointProviderType.AwsEks)]
    [InlineData(AccountType.AmazonWebServicesAccount, KubernetesApiEndpointProviderType.AwsEks)]
    [InlineData(AccountType.AmazonWebServicesRoleAccount, KubernetesApiEndpointProviderType.AwsEks)]
    [InlineData(AccountType.AmazonWebServicesOidcAccount, KubernetesApiEndpointProviderType.AwsEks)]
    [InlineData(AccountType.AzureServicePrincipal, KubernetesApiEndpointProviderType.AzureAks)]
    [InlineData(AccountType.AzureOidc, KubernetesApiEndpointProviderType.AzureAks)]
    [InlineData(AccountType.GoogleCloudAccount, KubernetesApiEndpointProviderType.GcpGke)]
    public void AccountType_CompatibleWithClusterType_IsAccepted(AccountType accountType, KubernetesApiEndpointProviderType providerType)
    {
        KubernetesApiTargetRules.CheckAccountType(accountType, providerType).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(AccountType.AmazonWebServicesAccount, KubernetesApiEndpointProviderType.None, "ProviderType")]
    [InlineData(AccountType.AmazonWebServicesRoleAccount, KubernetesApiEndpointProviderType.AzureAks, "ProviderType")]
    [InlineData(AccountType.AzureServicePrincipal, KubernetesApiEndpointProviderType.AwsEks, "ProviderType")]
    [InlineData(AccountType.GoogleCloudAccount, KubernetesApiEndpointProviderType.None, "ProviderType")]
    [InlineData(AccountType.SshKeyPair, KubernetesApiEndpointProviderType.None, "ResourceReferences")]
    [InlineData(AccountType.OpenClawGateway, KubernetesApiEndpointProviderType.None, "ResourceReferences")]
    public void AccountType_IncompatibleWithClusterType_IsRejected_OnTheRightField(AccountType accountType, KubernetesApiEndpointProviderType providerType, string field)
    {
        Fields(KubernetesApiTargetRules.CheckAccountType(accountType, providerType)).ShouldBe(new[] { field });
    }

    [Fact]
    public void Eks_WithoutClusterName_IsRejected()
    {
        Fields(KubernetesApiTargetRules.CheckProviderConfig(Endpoint(KubernetesApiEndpointProviderType.AwsEks, new KubernetesApiAwsEksConfig { Region = "us-east-1" }))).ShouldBe(new[] { "ProviderConfig.ClusterName" });
    }

    [Fact]
    public void Eks_WithoutRegion_OnANonEksUrl_IsRejected()
    {
        Fields(KubernetesApiTargetRules.CheckProviderConfig(Endpoint(KubernetesApiEndpointProviderType.AwsEks, new KubernetesApiAwsEksConfig { ClusterName = "prod" }))).ShouldBe(new[] { "ProviderConfig.Region" });
    }

    [Fact]
    public void Eks_WithoutRegion_OnAnEksUrl_IsAccepted()
    {
        KubernetesApiTargetRules.CheckProviderConfig(Endpoint(KubernetesApiEndpointProviderType.AwsEks, new KubernetesApiAwsEksConfig { ClusterName = "prod" }, "https://ABCDEF0123.gr7.eu-central-1.eks.amazonaws.com")).ShouldBeEmpty();
    }

    [Fact]
    public void Eks_AssumeRoleThatIsNotAnArn_IsRejected()
    {
        Fields(KubernetesApiTargetRules.CheckProviderConfig(Endpoint(KubernetesApiEndpointProviderType.AwsEks, new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "us-east-1", AssumeRoleArn = "deployer" }))).ShouldBe(new[] { "ProviderConfig.AssumeRoleArn" });
    }

    [Fact]
    public void Aks_RequiresClusterAndResourceGroup()
    {
        Fields(KubernetesApiTargetRules.CheckProviderConfig(Endpoint(KubernetesApiEndpointProviderType.AzureAks, new KubernetesApiAzureAksConfig()))).ShouldBe(new[] { "ProviderConfig.ClusterName", "ProviderConfig.ResourceGroup" });
    }

    [Fact]
    public void Gke_RequiresClusterProjectAndZoneOrRegion()
    {
        Fields(KubernetesApiTargetRules.CheckProviderConfig(Endpoint(KubernetesApiEndpointProviderType.GcpGke, new KubernetesApiGcpGkeConfig()))).ShouldBe(new[] { "ProviderConfig.ClusterName", "ProviderConfig.Project", "ProviderConfig.Zone" });
    }

    [Theory]
    [InlineData("europe-west1-b", null)]
    [InlineData(null, "europe-west1")]
    public void Gke_ZoneOrRegion_IsEnough(string zone, string region)
    {
        KubernetesApiTargetRules.CheckProviderConfig(Endpoint(KubernetesApiEndpointProviderType.GcpGke, new KubernetesApiGcpGkeConfig { ClusterName = "c", Project = "p", Zone = zone, Region = region })).ShouldBeEmpty();
    }

    [Fact]
    public void CloudClusterType_WithoutSettings_IsRejected()
    {
        Fields(KubernetesApiTargetRules.CheckProviderConfig(Endpoint(KubernetesApiEndpointProviderType.AzureAks, null))).ShouldBe(new[] { "ProviderConfig" });
    }

    [Fact]
    public void ProviderSettingsThatAreNotJson_AreRejected()
    {
        Fields(KubernetesApiTargetRules.CheckProviderConfig(new KubernetesApiEndpointDto { ClusterUrl = "https://k", ProviderType = KubernetesApiEndpointProviderType.AwsEks, ProviderConfig = "{not json" })).ShouldBe(new[] { "ProviderConfig" });
    }

    [Fact]
    public void NoClusterType_NeedsNoSettings()
    {
        KubernetesApiTargetRules.CheckProviderConfig(Endpoint(KubernetesApiEndpointProviderType.None, null)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(KubernetesApiEndpointProviderType.None, false, false, false, 1)]
    [InlineData(KubernetesApiEndpointProviderType.None, true, false, false, 0)]     // the pod's service account
    [InlineData(KubernetesApiEndpointProviderType.None, false, false, true, 0)]     // an account or a client certificate
    [InlineData(KubernetesApiEndpointProviderType.AwsEks, false, false, false, 1)]
    [InlineData(KubernetesApiEndpointProviderType.AwsEks, false, true, false, 0)]   // the EKS instance role
    [InlineData(KubernetesApiEndpointProviderType.AwsEks, false, false, true, 0)]
    [InlineData(KubernetesApiEndpointProviderType.AzureAks, false, false, false, 1)]
    [InlineData(KubernetesApiEndpointProviderType.GcpGke, true, false, false, 0)]
    public void Target_NeedsSomethingToLogInWith(KubernetesApiEndpointProviderType type, bool usePodServiceAccount, bool useInstanceRole, bool hasAccountOrClientCertificate, int expectedFailures)
    {
        var endpoint = Endpoint(type, type == KubernetesApiEndpointProviderType.AwsEks ? new KubernetesApiAwsEksConfig { ClusterName = "c", Region = "us-east-1", UseInstanceRole = useInstanceRole } : null);
        endpoint.UsePodServiceAccount = usePodServiceAccount;

        Fields(KubernetesApiTargetRules.CheckHasIdentity(endpoint, hasAccountOrClientCertificate)).ShouldBe(Enumerable.Repeat("ResourceReferences", expectedFailures).ToArray());
    }

    [Fact]
    public void Identity_WithProviderSettingsThatAreNotJson_IsReportedNotThrown()
    {
        var endpoint = new KubernetesApiEndpointDto { ProviderType = KubernetesApiEndpointProviderType.AwsEks, ProviderConfig = "{not json" };

        KubernetesApiTargetRules.AuthenticatesWithoutAccount(endpoint).ShouldBeFalse();
        Fields(KubernetesApiTargetRules.CheckHasIdentity(endpoint, false)).ShouldBe(new[] { "ResourceReferences" });
    }

    // The region may be left out exactly when the kubectl context builder will read it from the URL.
    [Theory]
    [InlineData("https://ABC.gr7.us-west-2.eks.amazonaws.com")]
    [InlineData("https://abc.us-gov-west-1.eks.amazonaws.com")]
    [InlineData("https://abc.yl4.cn-north-1.eks.amazonaws.com.cn")]
    [InlineData("https://abc.sk1.us-east-1.eks.amazonaws.com:443")]
    [InlineData("https://kube.example:6443")]
    [InlineData("not a url")]
    public void EksRegionLeftOut_IsAccepted_ExactlyWhenTheDeploymentCanReadItFromTheUrl(string url)
    {
        var accepted = !KubernetesApiTargetRules.CheckProviderConfig(Endpoint(KubernetesApiEndpointProviderType.AwsEks, new KubernetesApiAwsEksConfig { ClusterName = "c" }, url)).Any();
        var deployRegion = Squid.Core.Services.DeploymentExecution.Kubernetes.KubernetesApiAuthentication.ResolveAwsRegion(null, url).Region;

        accepted.ShouldBe(deployRegion != null);
    }

    // Drift guard: the scripts receive the region from KubernetesApiAuthentication.ResolveAwsRegion and never parse the
    // URL themselves, so the validator and the deployment read an EKS URL with one parser.
    [Theory]
    [InlineData("KubectlContext.sh")]
    [InlineData("KubectlContextSetup.sh")]
    [InlineData("KubectlContext.ps1")]
    public void ContextScripts_TakeTheRegionFromTheServer_AndDoNotParseTheEksUrl(string script)
    {
        var content = Squid.Core.Services.Common.UtilService.GetEmbeddedScriptContent(script);

        content.ShouldContain("{{AwsRegion}}");
        content.ShouldNotContain("eks.amazonaws", customMessage: $"drift detected — {script} parses the EKS URL itself; keep the one parser in KubernetesApiAuthentication.AwsRegionFromClusterUrl");
    }

    [Theory]
    [InlineData("8080", 0)]
    [InlineData("0", 1)]
    [InlineData("70000", 1)]
    [InlineData("abc", 1)]
    [InlineData(null, 1)]
    public void Proxy_WithAHost_NeedsAValidPort(string port, int expectedFailures)
    {
        KubernetesApiTargetRules.CheckProxy(new KubernetesApiEndpointProxyConfig { Host = "proxy", Port = port }).Count().ShouldBe(expectedFailures);
    }

    [Fact]
    public void Proxy_WithoutAHost_IsNotChecked()
    {
        KubernetesApiTargetRules.CheckProxy(new KubernetesApiEndpointProxyConfig { Port = "abc" }).ShouldBeEmpty();
    }
}
