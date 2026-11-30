using Squid.CloudAuth.Azure;

namespace Squid.Calamari.Tests.CloudAuth.Azure;

/// <summary>
/// The hosts of each Azure cloud, as the Azure CLI has them (<c>az cloud show --name &lt;cloud&gt; --query
/// "{authority: endpoints.activeDirectory, arm: endpoints.resourceManager}"</c>). A wrong host signs a secret in at the wrong
/// cloud, so each is pinned literally.
/// </summary>
public class AzureCloudsTests
{
    [Theory]
    [InlineData("AzureCloud", "https://login.microsoftonline.com/", "https://management.azure.com/", "https://management.azure.com/.default")]
    [InlineData("AzureChinaCloud", "https://login.chinacloudapi.cn/", "https://management.chinacloudapi.cn/", "https://management.chinacloudapi.cn/.default")]
    [InlineData("AzureUSGovernment", "https://login.microsoftonline.us/", "https://management.usgovcloudapi.net/", "https://management.usgovcloudapi.net/.default")]
    public void EachCloud_HasTheAzureCliHosts(string name, string authority, string resourceManager, string resourceManagerScope)
    {
        var cloud = AzureClouds.Find(name);

        cloud.Name.ShouldBe(name);
        cloud.AuthorityHost.AbsoluteUri.ShouldBe(authority);
        cloud.ResourceManager.AbsoluteUri.ShouldBe(resourceManager);
        cloud.ResourceManagerScope.ShouldBe(resourceManagerScope);
    }

    [Theory]
    [InlineData("AzureGermanCloud")]
    [InlineData("AzureStackHub")]
    [InlineData("azurecloud")]
    [InlineData("")]
    [InlineData(null)]
    public void OtherClouds_AreNotFound_SoCallersKeepTheAzureCli(string name)
    {
        AzureClouds.Find(name).ShouldBeNull();
    }

    [Fact]
    public void All_IsExactlyTheThreeClouds()
    {
        AzureClouds.All.Select(c => c.Name).ShouldBe(new[] { "AzureCloud", "AzureChinaCloud", "AzureUSGovernment" });
    }

    [Theory]
    [InlineData("https://management.azure.com/", "https://management.azure.com/.default")]
    [InlineData("http://127.0.0.1:5000", "http://127.0.0.1:5000/.default")]
    public void DefaultScope_IsTheResourceFollowedByDotDefault(string resource, string expected)
    {
        AzureClouds.DefaultScope(new Uri(resource)).ShouldBe(expected);
    }
}
