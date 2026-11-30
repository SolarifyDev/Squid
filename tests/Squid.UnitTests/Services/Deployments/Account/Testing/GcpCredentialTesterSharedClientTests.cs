using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.Deployments.Account.Testing.Testers;
using Squid.Message.Models.Deployments.Account;

namespace Squid.UnitTests.Services.Deployments.Account.Testing;

/// <summary>
/// The Google Cloud account's Test connection signs its assertion and exchanges it through the code squid-calamari's GKE
/// plugin uses (Squid.CloudAuth). These pin that what Google receives is byte for byte what the tester sent before the
/// move: the same form (grant_type then assertion), the same JWT header and claims bytes (an RS256 PKCS#1 signature is
/// deterministic, so equal signing input and key mean an equal assertion), and the same verdicts.
/// </summary>
public class GcpCredentialTesterSharedClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    private static (string Json, RSA Key) ServiceAccountKey(string tokenUri)
    {
        var rsa = RSA.Create(2048);
        var json = JsonSerializer.Serialize(new Dictionary<string, string> { ["type"] = "service_account", ["private_key_id"] = "kid-1", ["client_email"] = "deployer@proj.iam.gserviceaccount.com", ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(), ["token_uri"] = tokenUri });

        return (json, rsa);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Theory]
    [InlineData("https://oauth2.googleapis.com/token", "https://oauth2.googleapis.com/token")]
    [InlineData("https://oauth2.europe-west3.rep.googleapis.com/token", "https://oauth2.europe-west3.rep.googleapis.com/token")]
    [InlineData("https://attacker.example/token", "https://oauth2.googleapis.com/token")]
    [InlineData("http://oauth2.googleapis.com/token", "https://oauth2.googleapis.com/token")]
    public async Task RequestBody_IsUnchanged(string keyTokenUri, string expectedTokenUri)
    {
        var (json, rsa) = ServiceAccountKey(keyTokenUri);
        var http = new FakeHttp(HttpStatusCode.OK, """{"access_token":"never-returned","expires_in":3599}""", "application/json");

        await new GcpCredentialTester(http.Factory(), new FixedClock(Now)).TestAsync(new GcpCredentials { JsonKey = json }, CancellationToken.None);

        http.Request.Method.ShouldBe(HttpMethod.Post);
        http.Request.RequestUri!.ToString().ShouldBe(expectedTokenUri);
        http.Request.Content!.Headers.ContentType!.ToString().ShouldBe("application/x-www-form-urlencoded");

        var expectedHeader = """{"alg":"RS256","typ":"JWT"}""";
        var expectedClaims = $$"""{"iss":"deployer@proj.iam.gserviceaccount.com","scope":"https://www.googleapis.com/auth/cloud-platform","aud":"{{expectedTokenUri}}","iat":{{Now.ToUnixTimeSeconds()}},"exp":{{Now.AddMinutes(10).ToUnixTimeSeconds()}}}""";
        var signingInput = $"{Base64Url(Encoding.UTF8.GetBytes(expectedHeader))}.{Base64Url(Encoding.UTF8.GetBytes(expectedClaims))}";
        var expectedAssertion = $"{signingInput}.{Base64Url(rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";

        http.RequestBody.ShouldBe($"grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Ajwt-bearer&assertion={Uri.EscapeDataString(expectedAssertion)}");
    }

    [Theory]
    [InlineData(400, """{"error":"invalid_grant","error_description":"Invalid JWT Signature."}""", "Google rejected the key: invalid_grant — Invalid JWT Signature.. The key may have been deleted or disabled, or the service account no longer exists.", "invalid_grant: Invalid JWT Signature.")]
    [InlineData(400, """{"error":"invalid_scope"}""", "Google refused the key: invalid_scope — ", "invalid_scope: ")]
    [InlineData(502, "<html>bad gateway</html>", "Google refused the key: unknown — <html>bad gateway</html>", "unknown: <html>bad gateway</html>")]
    [InlineData(502, "[]", "Google refused the key: unknown — []", "unknown: []")]
    public async Task Refusals_AreReportedAsBefore(int status, string body, string cause, string output)
    {
        var (json, _) = ServiceAccountKey("https://oauth2.googleapis.com/token");
        var http = new FakeHttp((HttpStatusCode)status, body, "application/json");

        var result = await new GcpCredentialTester(http.Factory(), new FixedClock(Now)).TestAsync(new GcpCredentials { JsonKey = json }, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe(cause);
        result.Output.ShouldBe(output);
    }

    [Fact]
    public async Task Accepted_NamesTheServiceAccount_AndNeverTheToken()
    {
        var (json, _) = ServiceAccountKey("https://oauth2.googleapis.com/token");
        var http = new FakeHttp(HttpStatusCode.OK, """{"access_token":"never-returned","expires_in":3599}""", "application/json");

        var result = await new GcpCredentialTester(http.Factory(), new FixedClock(Now)).TestAsync(new GcpCredentials { JsonKey = json }, CancellationToken.None);

        result.Successful.ShouldBeTrue();
        result.Cause.ShouldBe("Google accepted the key of deployer@proj.iam.gserviceaccount.com.");
        result.Identity.ShouldBe("deployer@proj.iam.gserviceaccount.com");
        (result.Cause + result.Output).ShouldNotContain("never-returned");
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
