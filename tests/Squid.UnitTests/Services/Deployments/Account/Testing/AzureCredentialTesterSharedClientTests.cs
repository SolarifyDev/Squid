using System.Net;
using System.Net.Http;
using Squid.CloudAuth.Azure;
using Squid.Core.Services.Deployments.Account.Testing.Testers;
using Squid.Message.Models.Deployments.Account;

namespace Squid.UnitTests.Services.Deployments.Account.Testing;

/// <summary>
/// The Azure account's Test connection now signs in through the token client squid-calamari's AKS plugin uses
/// (Squid.CloudAuth). These pin that what Entra ID receives is byte for byte what the tester sent before the move, and that
/// the tester and the plugin agree on the public cloud's authority.
/// </summary>
public class AzureCredentialTesterSharedClientTests
{
    [Fact]
    public async Task ServicePrincipal_RequestBody_IsUnchanged()
    {
        var http = new FakeHttp(HttpStatusCode.OK, "{}", "application/json");

        await new AzureCredentialTester(http.Factory()).TestAsync(new AzureServicePrincipalCredentials { TenantId = "tenant-1", ClientId = "client-1", Key = "client-secret-value" }, CancellationToken.None);

        http.Request.Method.ShouldBe(HttpMethod.Post);
        http.Request.RequestUri!.ToString().ShouldBe("https://login.microsoftonline.com/tenant-1/oauth2/v2.0/token");
        http.RequestBody.ShouldBe("client_secret=client-secret-value&client_id=client-1&scope=https%3A%2F%2Fmanagement.azure.com%2F.default&grant_type=client_credentials");
    }

    [Fact]
    public async Task Oidc_RequestBody_IsUnchanged()
    {
        var http = new FakeHttp(HttpStatusCode.OK, "{}", "application/json");

        await new AzureCredentialTester(http.Factory()).TestAsync(new AzureOidcCredentials { TenantId = "t", ClientId = "c", Jwt = "federated.jwt" }, CancellationToken.None);

        http.RequestBody.ShouldBe("client_assertion_type=urn%3Aietf%3Aparams%3Aoauth%3Aclient-assertion-type%3Ajwt-bearer&client_assertion=federated.jwt&client_id=c&scope=https%3A%2F%2Fmanagement.azure.com%2F.default&grant_type=client_credentials");
    }

    [Fact]
    public async Task EmptySecret_IsStillSent_AsBefore()
    {
        var http = new FakeHttp(HttpStatusCode.Unauthorized, """{"error":"invalid_client","error_description":"AADSTS7000215: Invalid client secret provided."}""", "application/json");

        var result = await new AzureCredentialTester(http.Factory()).TestAsync(new AzureServicePrincipalCredentials { TenantId = "t", ClientId = "c" }, CancellationToken.None);

        http.RequestBody.ShouldStartWith("client_secret=&client_id=c&");
        result.Cause.ShouldBe("Azure rejected the client secret: AADSTS7000215 — the secret is wrong. Use the secret's value, not its id.");
        result.Output.ShouldBe("AADSTS7000215: Invalid client secret provided.");
    }

    [Fact]
    public async Task ErrorBodyThatIsNotAnObject_FailsTheTest_InsteadOfThrowing()
    {
        var http = new FakeHttp(HttpStatusCode.BadGateway, "[]", "application/json");

        var result = await new AzureCredentialTester(http.Factory()).TestAsync(new AzureServicePrincipalCredentials { TenantId = "t", ClientId = "c", Key = "k" }, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe("Azure refused the sign-in: []");
    }

    [Fact]
    public void Authority_IsThePublicCloudsAuthorityHost_TheSamePluginUses()
    {
        new Uri(AzureCredentialTester.Authority + "/").ShouldBe(AzureClouds.Public.AuthorityHost);
    }
}
