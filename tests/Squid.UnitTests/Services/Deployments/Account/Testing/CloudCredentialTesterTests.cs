using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.Deployments.Account.Testing.Testers;
using Squid.Message.Models.Deployments.Account;

namespace Squid.UnitTests.Services.Deployments.Account.Testing;

public class CloudCredentialTesterTests
{
    // ── Azure ───────────────────────────────────────────────────────────────

    private static AzureServicePrincipalCredentials ServicePrincipal => new() { TenantId = "tenant-1", ClientId = "client-1", Key = "client-secret-value", SubscriptionNumber = "sub" };

    [Fact]
    public async Task Azure_SignedIn_PostsClientCredentialsToTheTenant()
    {
        var http = new FakeHttp(HttpStatusCode.OK, """{"token_type":"Bearer","access_token":"never-returned"}""", "application/json");

        var result = await new AzureCredentialTester(http.Factory()).TestAsync(ServicePrincipal, CancellationToken.None);

        result.Successful.ShouldBeTrue();
        result.Identity.ShouldBe("client-1");
        http.Request.RequestUri.ToString().ShouldBe("https://login.microsoftonline.com/tenant-1/oauth2/v2.0/token");
        http.RequestBody.ShouldContain("grant_type=client_credentials");
        http.RequestBody.ShouldContain("client_secret=client-secret-value");
        (result.Cause + result.Output).ShouldNotContain("never-returned");
    }

    [Theory]
    [InlineData("AADSTS7000215: Invalid client secret provided.", "Azure rejected the client secret: AADSTS7000215 — the secret is wrong. Use the secret's value, not its id.")]
    [InlineData("AADSTS90002: Tenant 'x' not found.", "Azure does not know this tenant: AADSTS90002 — check the tenant id.")]
    [InlineData("AADSTS700016: Application not found in the directory.", "Azure does not know this application (client) id in the tenant: AADSTS700016.")]
    [InlineData("AADSTS50000: Something else.\r\nTrace ID: 1", "Azure refused the sign-in: AADSTS50000: Something else.")]
    public async Task Azure_Refused_ExplainsTheAadstsCode(string description, string cause)
    {
        var http = new FakeHttp(HttpStatusCode.BadRequest, JsonSerializer.Serialize(new { error = "invalid_client", error_description = description }), "application/json");

        var result = await new AzureCredentialTester(http.Factory()).TestAsync(ServicePrincipal, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe(cause);
    }

    [Fact]
    public async Task AzureOidc_SignsInWithTheFederatedToken()
    {
        var http = new FakeHttp(HttpStatusCode.OK, "{}", "application/json");

        await new AzureCredentialTester(http.Factory()).TestAsync(new AzureOidcCredentials { TenantId = "t", ClientId = "c", Jwt = "federated.jwt" }, CancellationToken.None);

        http.RequestBody.ShouldContain("client_assertion=federated.jwt");
        http.RequestBody.ShouldContain("client_assertion_type=urn%3Aietf%3Aparams%3Aoauth%3Aclient-assertion-type%3Ajwt-bearer");
    }

    [Fact]
    public async Task Azure_WithoutTenant_FailsWithoutCallingOut()
    {
        var http = new FakeHttp(HttpStatusCode.OK, "{}");

        var result = await new AzureCredentialTester(http.Factory()).TestAsync(new AzureServicePrincipalCredentials { ClientId = "c", Key = "k" }, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        http.Request.ShouldBeNull();
    }

    // ── Google Cloud ────────────────────────────────────────────────────────

    private static (string Json, RSA Key) ServiceAccountKey(string tokenUri = "https://oauth2.googleapis.com/token")
    {
        var rsa = RSA.Create(2048);
        var json = JsonSerializer.Serialize(new Dictionary<string, string> { ["type"] = "service_account", ["client_email"] = "deployer@proj.iam.gserviceaccount.com", ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(), ["token_uri"] = tokenUri });

        return (json, rsa);
    }

    private static byte[] FromBase64Url(string text) => Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/').PadRight(text.Length + (4 - text.Length % 4) % 4, '='));

    [Fact]
    public async Task Gcp_ExchangesAnAssertionSignedByTheKey_ForAToken()
    {
        var (json, rsa) = ServiceAccountKey();
        var http = new FakeHttp(HttpStatusCode.OK, """{"access_token":"never-returned"}""", "application/json");

        var result = await new GcpCredentialTester(http.Factory()).TestAsync(new GcpCredentials { JsonKey = json }, CancellationToken.None);

        result.Successful.ShouldBeTrue();
        result.Identity.ShouldBe("deployer@proj.iam.gserviceaccount.com");

        var assertion = Uri.UnescapeDataString(http.RequestBody.Split('&').Single(p => p.StartsWith("assertion=")).Substring("assertion=".Length));
        var parts = assertion.Split('.');
        rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).ShouldBeTrue("the assertion must be signed by the key's private key");
        Encoding.UTF8.GetString(FromBase64Url(parts[1])).ShouldContain("\"iss\":\"deployer@proj.iam.gserviceaccount.com\"");
    }

    [Fact]
    public async Task Gcp_KeyRevoked_SaysSo()
    {
        var (json, _) = ServiceAccountKey();
        var http = new FakeHttp(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"Invalid JWT Signature."}""", "application/json");

        var result = await new GcpCredentialTester(http.Factory()).TestAsync(new GcpCredentials { JsonKey = json }, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldStartWith("Google rejected the key: invalid_grant — Invalid JWT Signature.");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"type":"authorized_user","client_email":"a","private_key":"b"}""")]
    [InlineData("""{"type":"service_account","client_email":"a"}""")]
    public async Task Gcp_NotAServiceAccountKey_FailsWithoutCallingOut(string json)
    {
        var http = new FakeHttp(HttpStatusCode.OK, "{}");

        var result = await new GcpCredentialTester(http.Factory()).TestAsync(new GcpCredentials { JsonKey = json }, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        http.Request.ShouldBeNull();
    }

    [Fact]
    public async Task Gcp_DamagedPrivateKey_FailsWithoutCallingOut()
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, string> { ["type"] = "service_account", ["client_email"] = "a@b", ["private_key"] = "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----" });
        var http = new FakeHttp(HttpStatusCode.OK, "{}");

        var result = await new GcpCredentialTester(http.Factory()).TestAsync(new GcpCredentials { JsonKey = json }, CancellationToken.None);

        result.Cause.ShouldContain("cannot be read");
        http.Request.ShouldBeNull();
    }

    [Fact]
    public async Task Gcp_ATokenUriOutsideGoogle_IsNotCalled()
    {
        var (json, _) = ServiceAccountKey("https://attacker.example/token");
        var http = new FakeHttp(HttpStatusCode.OK, "{}");

        await new GcpCredentialTester(http.Factory()).TestAsync(new GcpCredentials { JsonKey = json }, CancellationToken.None);

        http.Request.RequestUri.ToString().ShouldBe(GcpCredentialTester.DefaultTokenUri);
    }
}
