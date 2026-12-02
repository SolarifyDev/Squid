using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Google.Apis.Auth.OAuth2;
using Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;
using Squid.CloudAuth.Google;

namespace Squid.Calamari.Tests.CloudAuth.Google;

/// <summary>
/// The service account sign-in squid-calamari's GKE plugin sends, compared with Google.Apis.Auth — Google's own .NET client,
/// built on the same protocol as google-auth (gcloud) and golang.org/x/oauth2 (gke-gcloud-auth-plugin) — signing in with the
/// same key at the same frozen time and posting to the same captured transport. RS256 (RSASSA-PKCS1-v1_5) is
/// deterministic, so the two requests are compared byte for byte as well as field by field.
/// </summary>
public class GoogleJwtBearerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    private const string TokenResponse = """{"access_token":"ya29.access-token","expires_in":3599,"token_type":"Bearer"}""";

    internal static (GoogleServiceAccountKey Key, RSA Rsa) ServiceAccount(string tokenUri = GoogleEndpoints.DefaultTokenUri, string keyId = "a1b2c3d4e5f6", string email = "deployer@proj-1.iam.gserviceaccount.com")
    {
        var rsa = RSA.Create(2048);

        return (new GoogleServiceAccountKey("service_account", email, rsa.ExportPkcs8PrivateKeyPem(), keyId, tokenUri, "googleapis.com"), rsa);
    }

    private static async Task<(HttpRequestMessage Request, string Body)> SquidRequestAsync(GoogleServiceAccountKey key)
    {
        var google = new FakeAws().Respond(HttpStatusCode.OK, TokenResponse);

        await new GoogleTokenClient(google.Client(), new FixedClock(Now)).RequestTokenAsync(new Uri(key.TokenUri), GoogleJwtBearer.ServiceAccountAssertion(key, key.TokenUri, GoogleEndpoints.GkeScopes, Now), CancellationToken.None);

        return google.Requests.Single();
    }

    private static async Task<(HttpRequestMessage Request, string Body)> ReferenceRequestAsync(GoogleServiceAccountKey key)
    {
        var google = new FakeAws().Respond(HttpStatusCode.OK, TokenResponse);
        var initializer = new ServiceAccountCredential.Initializer(key.ClientEmail, key.TokenUri) { Scopes = GoogleEndpoints.GkeScopes, KeyId = key.PrivateKeyId, Clock = new ReferenceClock(Now), HttpClientFactory = new ReferenceHttpClientFactory(google) };

        await new ServiceAccountCredential(initializer.FromPrivateKey(key.PrivateKey)).GetAccessTokenForRequestAsync();

        return google.Requests.Single();
    }

    [Theory]
    [InlineData("https://oauth2.googleapis.com/token", "a1b2c3d4e5f6")]
    [InlineData("https://oauth2.googleapis.com/token", null)]
    [InlineData("https://oauth2.europe-west3.rep.googleapis.com/token", "0f9e8d7c")]
    public async Task TokenRequest_FieldByField_IsGoogleApisAuths(string tokenUri, string keyId)
    {
        var (key, rsa) = ServiceAccount(tokenUri, keyId);

        var squid = await SquidRequestAsync(key);
        var reference = await ReferenceRequestAsync(key);

        squid.Request.Method.ShouldBe(reference.Request.Method);
        squid.Request.RequestUri.ShouldBe(reference.Request.RequestUri);
        squid.Request.Content!.Headers.ContentType!.MediaType.ShouldBe(reference.Request.Content!.Headers.ContentType!.MediaType);
        Form(squid.Body).Keys.ShouldBe(Form(reference.Body).Keys, "the same fields in the same order");
        Form(squid.Body)["grant_type"].ShouldBe(Form(reference.Body)["grant_type"]);
        JwtHeader(squid.Body).OrderBy(p => p.Key).ShouldBe(JwtHeader(reference.Body).OrderBy(p => p.Key));

        // Google.Apis.Auth's payload class always writes its non-nullable email_verified (false); no other client sends it.
        var referenceClaims = JwtClaims(reference.Body);
        referenceClaims.Remove("email_verified", out var emailVerified).ShouldBeTrue();
        emailVerified.ShouldBe("false");
        JwtClaims(squid.Body).OrderBy(p => p.Key).ShouldBe(referenceClaims.OrderBy(p => p.Key));

        foreach (var body in new[] { squid.Body, reference.Body })
        {
            var parts = Assertion(body).Split('.');
            rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).ShouldBeTrue("both RS256 with the key's private key");
        }
    }

    [Fact]
    public async Task TokenRequest_Bytes_AreGolangOauth2sLayout_WithIatAtTheRequestTime()
    {
        // golang.org/x/oauth2 (jws.Header, jws.ClaimSet, url.Values.Encode) writes exactly these bytes, except that it
        // backdates iat (and so exp) by 10 seconds; RS256 makes the signature a function of these bytes and the key.
        var (key, rsa) = ServiceAccount();

        var (_, body) = await SquidRequestAsync(key);

        var header = """{"alg":"RS256","typ":"JWT","kid":"a1b2c3d4e5f6"}""";
        var claims = $$"""{"iss":"deployer@proj-1.iam.gserviceaccount.com","scope":"https://www.googleapis.com/auth/cloud-platform https://www.googleapis.com/auth/userinfo.email","aud":"https://oauth2.googleapis.com/token","exp":{{Now.AddHours(1).ToUnixTimeSeconds()}},"iat":{{Now.ToUnixTimeSeconds()}}}""";
        var signingInput = $"{GoogleJwtBearer.Base64Url(Encoding.UTF8.GetBytes(header))}.{GoogleJwtBearer.Base64Url(Encoding.UTF8.GetBytes(claims))}";
        var assertion = $"{signingInput}.{GoogleJwtBearer.Base64Url(rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";

        body.ShouldBe($"assertion={Uri.EscapeDataString(assertion)}&grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Ajwt-bearer");
    }

    [Fact]
    public async Task TokenRequest_FieldByField()
    {
        var (key, rsa) = ServiceAccount();

        var (request, body) = await SquidRequestAsync(key);

        request.Method.ShouldBe(HttpMethod.Post);
        request.RequestUri!.ToString().ShouldBe("https://oauth2.googleapis.com/token");
        request.Content!.Headers.ContentType!.MediaType.ShouldBe("application/x-www-form-urlencoded");
        request.Headers.Authorization.ShouldBeNull();
        Form(body).Keys.ShouldBe(new[] { "assertion", "grant_type" });
        Form(body)["grant_type"].ShouldBe("urn:ietf:params:oauth:grant-type:jwt-bearer");

        JwtHeader(body).ShouldBe(new Dictionary<string, string> { ["alg"] = "RS256", ["typ"] = "JWT", ["kid"] = "a1b2c3d4e5f6" });
        JwtClaims(body).ShouldBe(new Dictionary<string, string> { ["iss"] = "deployer@proj-1.iam.gserviceaccount.com", ["scope"] = "https://www.googleapis.com/auth/cloud-platform https://www.googleapis.com/auth/userinfo.email", ["aud"] = "https://oauth2.googleapis.com/token", ["exp"] = Now.AddHours(1).ToUnixTimeSeconds().ToString(), ["iat"] = Now.ToUnixTimeSeconds().ToString() });

        var parts = Assertion(body).Split('.');
        rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).ShouldBeTrue("RS256 with the key's private key");
    }

    [Fact]
    public void GkeScopes_AreGkeGcloudAuthPlugins()
    {
        // cmd/gke-gcloud-auth-plugin defaultScopes: cloud-platform, and userinfo.email so GKE maps the token to the
        // service account's email (RBAC bindings name it) instead of its numeric id.
        GoogleEndpoints.GkeScopes.ShouldBe(new[] { "https://www.googleapis.com/auth/cloud-platform", "https://www.googleapis.com/auth/userinfo.email" });
    }

    [Theory]
    [InlineData("-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----")]
    [InlineData("not a pem at all")]
    public void Sign_WithAKeyThatIsNotRsaPem_ThrowsWhatCallersCatch(string pem)
    {
        var thrown = Should.Throw<Exception>(() => GoogleJwtBearer.Sign(pem, new byte[] { 1 }, new byte[] { 2 }));

        (thrown is CryptographicException or ArgumentException).ShouldBeTrue(thrown.GetType().FullName);
    }

    // === The answer ===

    [Theory]
    [InlineData("""{"access_token":"t","expires_in":3599}""", 3599)]
    [InlineData("""{"access_token":"t","expires_in":"1800","token_type":"Bearer"}""", 1800)]
    public async Task ExpiresAt_IsTheRequestTimePlusExpiresIn(string response, int seconds)
    {
        var google = new FakeAws().Respond(HttpStatusCode.OK, response);

        var token = await new GoogleTokenClient(google.Client(), new FixedClock(Now)).RequestTokenAsync(new Uri(GoogleEndpoints.DefaultTokenUri), "a.b.c", CancellationToken.None);

        token.Token.ShouldBe("t");
        token.ExpiresAt.ShouldBe(Now.AddSeconds(seconds));
    }

    [Theory]
    [InlineData("""{"expires_in":3599}""", "unknown: Google answered without an access_token.")]
    [InlineData("""{"access_token":"t"}""", "unknown: Google answered without expires_in.")]
    [InlineData("""{"access_token":"t","expires_in":0}""", "unknown: Google answered with an invalid expires_in: 0.")]
    [InlineData("""{"access_token":"t","expires_in":"soon"}""", "unknown: Google answered with an invalid expires_in: \"soon\".")]
    [InlineData("<html>proxy</html>", "unknown: Google answered with a token response that is not a JSON object.")]
    [InlineData("[]", "unknown: Google answered with a token response that is not a JSON object.")]
    public async Task MalformedSuccess_IsRefusedWithWhatWasMissing(string response, string expected)
    {
        var google = new FakeAws().Respond(HttpStatusCode.OK, response);

        var refused = await Should.ThrowAsync<GoogleServiceException>(() => new GoogleTokenClient(google.Client(), new FixedClock(Now)).RequestTokenAsync(new Uri(GoogleEndpoints.DefaultTokenUri), "a.b.c", CancellationToken.None));

        refused.Message.ShouldBe(expected);
    }

    [Theory]
    [InlineData("""{"error":"invalid_grant","error_description":"Invalid JWT Signature."}""", "invalid_grant", "Invalid JWT Signature.")]
    [InlineData("""{"error":"invalid_scope"}""", "invalid_scope", "")]
    [InlineData("[]", "unknown", "[]")]
    [InlineData("<html>bad gateway</html>", "unknown", "<html>bad gateway</html>")]
    public async Task Refusal_CarriesGooglesErrorAndDescription(string response, string error, string description)
    {
        var google = new FakeAws().Respond(HttpStatusCode.BadRequest, response);

        var refused = await Should.ThrowAsync<GoogleServiceException>(() => new GoogleTokenClient(google.Client()).RequestTokenAsync(new Uri(GoogleEndpoints.DefaultTokenUri), "a.b.c", CancellationToken.None));

        refused.Error.ShouldBe(error);
        refused.Description.ShouldBe(description);
    }

    [Theory]
    [InlineData("Invalid JWT Signature.", "Google rejected the key's signature: invalid_grant — the key was deleted or disabled, or it is not a key of sa@p.iam.gserviceaccount.com. Create a new JSON key for the service account and update the Google Cloud account.")]
    [InlineData("Invalid grant: account not found", "Google does not know service account sa@p.iam.gserviceaccount.com: invalid_grant — it was deleted or disabled. Enable it, or upload a key of an existing service account to the Google Cloud account.")]
    [InlineData("Invalid email or User ID", "Google does not know service account sa@p.iam.gserviceaccount.com: invalid_grant — it was deleted or disabled. Enable it, or upload a key of an existing service account to the Google Cloud account.")]
    [InlineData("Invalid JWT: Token must be a short-lived token (60 minutes) and in a reasonable timeframe. Check your iat and exp values in the JWT claim.", "Google rejected the assertion's validity period: invalid_grant — the Squid server's clock is wrong. Synchronise the server's clock (NTP).")]
    [InlineData("Something new\nsecond line", "Google refused the key of sa@p.iam.gserviceaccount.com: invalid_grant — Something new")]
    public void Explain_NamesTheCause(string description, string expected)
    {
        GoogleErrors.Explain(new GoogleServiceException("invalid_grant", description), "sa@p.iam.gserviceaccount.com").ShouldBe(expected);
    }

    [Fact]
    public void Explain_OtherErrors_KeepGooglesCode()
    {
        GoogleErrors.Explain(new GoogleServiceException("invalid_scope", "Invalid OAuth scope or ID token audience provided."), "sa@p").ShouldBe("Google refused the key of sa@p: invalid_scope — Invalid OAuth scope or ID token audience provided.");
    }

    // === Helpers ===

    private static Dictionary<string, string> Form(string body)
    {
        var parsed = HttpUtility.ParseQueryString(body);

        return parsed.AllKeys.ToDictionary(k => k, k => parsed[k]);
    }

    private static string Assertion(string body) => Form(body)["assertion"];

    private static Dictionary<string, string> JwtHeader(string body) => JwtPart(body, 0);

    private static Dictionary<string, string> JwtClaims(string body) => JwtPart(body, 1);

    private static Dictionary<string, string> JwtPart(string body, int index) => JsonDocument.Parse(FromBase64Url(Assertion(body).Split('.')[index])).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText());

    internal static byte[] FromBase64Url(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight(value.Length + (4 - value.Length % 4) % 4, '='));

    private sealed class ReferenceClock(DateTimeOffset now) : global::Google.Apis.Util.IClock
    {
        public DateTime Now => now.LocalDateTime;

        public DateTime UtcNow => now.UtcDateTime;
    }

    private sealed class ReferenceHttpClientFactory(HttpMessageHandler handler) : global::Google.Apis.Http.HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(global::Google.Apis.Http.CreateHttpClientArgs args) => handler;
    }
}
