using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Squid.Core.Services.Deployments.ExternalFeeds;

namespace Squid.UnitTests.Services.Deployments.ExternalFeeds;

public class DockerRegistryAuthHelperTests
{
    // A registry answers 401 with a realm of its choosing. The server only sends credentials to a realm that is HTTPS and not named or
    // addressed as the host itself, so a hostile registry cannot make Squid authenticate against its own loopback or intranet.
    [Theory]
    [InlineData("https://auth.example.com/token", true)]
    [InlineData("https://8.8.8.8/token", true)]
    [InlineData("https://[2001:4860:4860::8888]/token", true)]
    [InlineData("http://auth.example.com/token", false)]
    [InlineData("https://localhost/token", false)]
    [InlineData("https://localhost./token", false)]
    [InlineData("https://auth.localhost/token", false)]
    [InlineData("https://127.0.0.1/token", false)]
    [InlineData("https://10.1.2.3/token", false)]
    [InlineData("https://172.16.4.4/token", false)]
    [InlineData("https://192.168.0.9/token", false)]
    [InlineData("https://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://168.63.129.16/token", false)]
    [InlineData("https://100.64.0.1/token", false)]
    [InlineData("https://0.0.0.0/token", false)]
    [InlineData("https://[::]/token", false)]
    [InlineData("https://[::1]/token", false)]
    [InlineData("https://[::127.0.0.1]/token", false)]
    [InlineData("https://[64:ff9b::169.254.169.254]/token", false)]
    [InlineData("https://[fd00::1]/token", false)]
    [InlineData("https://[fe80::1]/token", false)]
    [InlineData("https://user:pass@auth.example.com/token", false)]
    public void TokenEndpoint_OnlyAcceptsHttpsPublicAddresses(string realm, bool allowed)
    {
        DockerRegistryAuthHelper.IsAllowedTokenEndpoint(new Uri(realm)).ShouldBe(allowed);
    }

    [Theory]
    [InlineData("https://10.0.1.5:5000/v2/", "https://10.0.1.5:5000/service/token", true)]
    [InlineData("http://harbor.internal:5000/v2/", "http://harbor.internal:5000/service/token", true)]
    [InlineData("http://10.0.1.5:5000/v2/", "http://10.0.1.5:5001/service/token", true)]
    [InlineData("https://10.0.1.5:5000/v2/", "https://10.0.1.6:5000/service/token", true)]
    [InlineData("https://10.0.1.5:5000/v2/", "http://10.0.1.6:5000/service/token", false)]
    [InlineData("https://registry.example.com/v2/", "https://10.0.1.6:5000/service/token", false)]
    [InlineData("https://registry.example.com/v2/", "https://127.0.0.1:5000/token", false)]
    [InlineData("https://registry.example.com/v2/", "https://localhost:5000/token", false)]
    [InlineData("https://10.0.1.5:5000/v2/", "https://169.254.169.254/token", false)]
    [InlineData("https://169.254.169.254/v2/", "https://169.254.169.254/token", false)]
    [InlineData("https://127.0.0.1:5000/v2/", "https://127.0.0.1:5000/token", true)]
    [InlineData("http://localhost:5000/v2/", "http://localhost:5000/token", true)]
    [InlineData("http://127.0.0.1:5000/v2/", "http://127.0.0.1:5001/token", true)]
    [InlineData("http://127.0.0.1:5000/v2/", "http://10.0.1.5:5000/token", true)]
    [InlineData("https://127.0.0.1:5000/v2/", "http://127.0.0.1:5001/token", false)]
    public void PrivateAndLoopbackRegistryTokenEndpoint_AllowsConfiguredOriginAndBlocksCrossOriginLoopbackDowngradeAndMetadata(string registry, string realm, bool allowed)
    {
        DockerRegistryAuthHelper.IsAllowedTokenEndpoint(new Uri(realm), new Uri(registry)).ShouldBe(allowed);
    }

    [Fact]
    public void DockerTokenEndpoint_RefusesARefusedRealm_SoNoCredentialIsForwarded()
    {
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer",
            "realm=\"https://127.0.0.1/token\",service=\"registry.example.com\""));

        DockerRegistryAuthHelper.TryBuildDockerTokenEndpoint(response, out var endpoint).ShouldBeFalse();
        endpoint.ShouldBeNull();
    }
}
