using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Squid.Calamari.Host;
using Squid.Calamari.Kubernetes.Credentials;
using Squid.Calamari.Kubernetes.Credentials.Providers.GcpGke;

namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

/// <summary>
/// <c>kube-credential --provider=gcp-gke</c> in place of <c>gke-gcloud-auth-plugin</c>: the service account key from the
/// credential file signs one JWT bearer assertion, exchanged at the key's token endpoint for a token whose expiry is
/// Google's <c>expires_in</c>; every refusal and malformed key named. Google is a <see cref="FakeAws"/>.
/// </summary>
public class GcpGkeCredentialProviderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    internal const string Email = "deployer@proj-1.iam.gserviceaccount.com";

    internal const string TokenResponse = """{"access_token":"ya29.gke-token","expires_in":3599,"token_type":"Bearer"}""";

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly List<string> _files = new();

    public void Dispose()
    {
        foreach (var file in _files) File.Delete(file);
        _rsa.Dispose();
    }

    internal static string KeyJson(RSA rsa, Action<Dictionary<string, string>> change = null)
    {
        var key = new Dictionary<string, string> { ["type"] = "service_account", ["project_id"] = "proj-1", ["private_key_id"] = "kid-1", ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(), ["client_email"] = Email, ["client_id"] = "1", ["token_uri"] = "https://oauth2.googleapis.com/token", ["universe_domain"] = "googleapis.com" };

        change?.Invoke(key);

        return JsonSerializer.Serialize(key);
    }

    private Dictionary<string, string> Env(string keyJson)
    {
        var file = AksClusterProviderTests.WriteCredentialFile((GoogleServiceAccount.KeyVariable, keyJson));
        _files.Add(file);

        return new Dictionary<string, string> { [KubeCredentialRequest.CredentialFileVariable] = file };
    }

    private static Task<KubeCredential> GetAsync(FakeAws google, Dictionary<string, string> env) => new GcpGkeCredentialProvider(google.Client(), new FixedClock(Now)).GetAsync(KubeCredentialRequest.Parse(new[] { "--provider=gcp-gke" }, env), CancellationToken.None);

    [Fact]
    public async Task SignsOneAssertion_WithTheKey_ForGkesScopes_AtTheKeysTokenEndpoint()
    {
        var google = new FakeAws().Respond(HttpStatusCode.OK, TokenResponse);

        var credential = await GetAsync(google, Env(KeyJson(_rsa)));

        credential.ShouldBe(new KubeCredential("ya29.gke-token", Now.AddSeconds(3599)));

        var (request, body) = google.Requests.Single();
        request.RequestUri!.ToString().ShouldBe("https://oauth2.googleapis.com/token");
        var form = HttpUtility.ParseQueryString(body);
        form["grant_type"].ShouldBe("urn:ietf:params:oauth:grant-type:jwt-bearer");

        var parts = form["assertion"]!.Split('.');
        _rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Squid.Calamari.Tests.CloudAuth.Google.GoogleJwtBearerTests.FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).ShouldBeTrue();
        var claims = JsonDocument.Parse(Squid.Calamari.Tests.CloudAuth.Google.GoogleJwtBearerTests.FromBase64Url(parts[1])).RootElement;
        claims.GetProperty("iss").GetString().ShouldBe(Email);
        claims.GetProperty("aud").GetString().ShouldBe("https://oauth2.googleapis.com/token");
        claims.GetProperty("scope").GetString().ShouldBe("https://www.googleapis.com/auth/cloud-platform https://www.googleapis.com/auth/userinfo.email");
        claims.GetProperty("iat").GetInt64().ShouldBe(Now.ToUnixTimeSeconds());
        claims.GetProperty("exp").GetInt64().ShouldBe(Now.AddHours(1).ToUnixTimeSeconds());
        JsonDocument.Parse(Squid.Calamari.Tests.CloudAuth.Google.GoogleJwtBearerTests.FromBase64Url(parts[0])).RootElement.GetProperty("kid").GetString().ShouldBe("kid-1");
    }

    [Theory]
    [InlineData(60)]
    [InlineData(3599)]
    [InlineData(43200)]
    public async Task ExpiresAt_IsTheRequestTimePlusGooglesExpiresIn(int seconds)
    {
        var google = new FakeAws().Respond(HttpStatusCode.OK, $$"""{"access_token":"t","expires_in":{{seconds}}}""");

        (await GetAsync(google, Env(KeyJson(_rsa)))).ExpiresAt.ShouldBe(Now.AddSeconds(seconds));
    }

    [Fact]
    public async Task KeyWithoutTokenUri_SignsInAtGooglesDefault()
    {
        var google = new FakeAws().Respond(HttpStatusCode.OK, TokenResponse);

        await GetAsync(google, Env(KeyJson(_rsa, k => k.Remove("token_uri"))));

        google.Requests.Single().Request.RequestUri!.ToString().ShouldBe("https://oauth2.googleapis.com/token");
    }

    [Fact]
    public async Task RegionalTokenEndpoint_IsUsedAsKeyed_AndIsTheAudience()
    {
        var google = new FakeAws().Respond(HttpStatusCode.OK, TokenResponse);

        await GetAsync(google, Env(KeyJson(_rsa, k => k["token_uri"] = "https://oauth2.europe-west3.rep.googleapis.com/token")));

        var (request, body) = google.Requests.Single();
        request.RequestUri!.ToString().ShouldBe("https://oauth2.europe-west3.rep.googleapis.com/token");
        JsonDocument.Parse(Squid.Calamari.Tests.CloudAuth.Google.GoogleJwtBearerTests.FromBase64Url(HttpUtility.ParseQueryString(body)["assertion"]!.Split('.')[1])).RootElement.GetProperty("aud").GetString().ShouldBe("https://oauth2.europe-west3.rep.googleapis.com/token");
    }

    [Fact]
    public async Task TheKeyIsReadOnlyFromTheCredentialFilesVariable_NotFromAmbientGoogleVariables()
    {
        var env = new Dictionary<string, string> { ["GOOGLE_APPLICATION_CREDENTIALS"] = "/var/run/ambient.json", ["GOOGLE_CREDENTIALS"] = KeyJson(_rsa) };

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(new FakeAws(), env));

        failure.Message.ShouldBe("the service account's JSON key (GOOGLE_SERVICE_ACCOUNT_KEY) was not passed to the credential plugin.");
    }

    public static IEnumerable<object[]> MalformedKeys() => new[]
    {
        new object[] { "not json", "the Google Cloud account's JSON key is not a JSON object. Upload the service account's JSON key file as Google Cloud created it." },
        new object[] { """{"type":"external_account","audience":"//iam.googleapis.com/x"}""", "the Google Cloud account's JSON key is not a service account key (type 'external_account'): squid-calamari signs in with a service account key's client_email and private_key." },
        new object[] { """{"type":"service_account","client_email":"a@b"}""", "the Google Cloud account's JSON key is not a service account key (type 'service_account'): squid-calamari signs in with a service account key's client_email and private_key." },
        new object[] { """{"type":"service_account","client_email":"a@b","private_key":"-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----\n"}""", "the private key in the JSON key of service account a@b cannot be read: it is damaged or not a PEM RSA key. Upload the service account's JSON key file as Google Cloud created it." },
        new object[] { """{"type":"service_account","client_email":"a@b","private_key":"x","token_uri":"oauth2.googleapis.com/token"}""", "the JSON key's token_uri 'oauth2.googleapis.com/token' is not an absolute https URL." }
    };

    [Theory]
    [MemberData(nameof(MalformedKeys))]
    public async Task MalformedKey_FailsBeforeCallingGoogle_NamingWhatIsWrong(string keyJson, string expected)
    {
        var google = new FakeAws();

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(google, Env(keyJson)));

        failure.Message.ShouldBe(expected);
        google.Requests.ShouldBeEmpty();
    }

    public static IEnumerable<object[]> Refusals() => new[]
    {
        new object[] { """{"error":"invalid_grant","error_description":"Invalid JWT Signature."}""", $"Google rejected the key's signature: invalid_grant — the key was deleted or disabled, or it is not a key of {Email}. Create a new JSON key for the service account and update the Google Cloud account. (while signing in service account {Email} at https://oauth2.googleapis.com/token; Google said: invalid_grant: Invalid JWT Signature.)" },
        new object[] { """{"error":"invalid_grant","error_description":"Invalid grant: account not found"}""", $"Google does not know service account {Email}: invalid_grant — it was deleted or disabled. Enable it, or upload a key of an existing service account to the Google Cloud account. (while signing in service account {Email} at https://oauth2.googleapis.com/token; Google said: invalid_grant: Invalid grant: account not found)" },
        new object[] { """{"error":"invalid_grant","error_description":"Invalid JWT: Token must be a short-lived token (60 minutes) and in a reasonable timeframe. Check your iat and exp values in the JWT claim."}""", $"Google rejected the assertion's validity period: invalid_grant — the Squid server's clock is wrong. Synchronise the server's clock (NTP). (while signing in service account {Email} at https://oauth2.googleapis.com/token; Google said: invalid_grant: Invalid JWT: Token must be a short-lived token (60 minutes) and in a reasonable timeframe. Check your iat and exp values in the JWT claim.)" },
        new object[] { """{"error":"invalid_scope","error_description":"Invalid OAuth scope or ID token audience provided."}""", $"Google refused the key of {Email}: invalid_scope — Invalid OAuth scope or ID token audience provided. (while signing in service account {Email} at https://oauth2.googleapis.com/token; Google said: invalid_scope: Invalid OAuth scope or ID token audience provided.)" }
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Refusal_NamesTheCause_AndKeepsGooglesWords(string response, string expected)
    {
        var google = new FakeAws().Respond(HttpStatusCode.BadRequest, response);

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(google, Env(KeyJson(_rsa))));

        failure.Message.ShouldBe(expected);
    }

    [Fact]
    public async Task Unreachable_SaysCheckTheNetwork()
    {
        var google = new FakeAws().Unreachable("Connection refused (oauth2.googleapis.com:443)");

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(google, Env(KeyJson(_rsa))));

        failure.Message.ShouldBe($"Squid could not reach Google at https://oauth2.googleapis.com/token while signing in service account {Email} at https://oauth2.googleapis.com/token: Connection refused (oauth2.googleapis.com:443). Check that the Squid server can reach Google Cloud (proxy, firewall, DNS).");
    }

    [Fact]
    public async Task Command_PrintsAnExecCredential_WithTheExpiry()
    {
        var google = new FakeAws().Respond(HttpStatusCode.OK, TokenResponse);
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var env = Env(KeyJson(_rsa));
        var handler = new KubeCredentialCliCommandHandler(KubeCredentialProviders.Credentials(google.Client(), new FixedClock(Now)), stdout, stderr, () => env);

        var exit = await handler.ExecuteAsync(new[] { "kube-credential", "--provider=gcp-gke" }, CancellationToken.None);

        exit.ShouldBe(0, stderr.ToString());
        stdout.ToString().TrimEnd().ShouldBe("""{"kind":"ExecCredential","apiVersion":"client.authentication.k8s.io/v1beta1","spec":{},"status":{"expirationTimestamp":"2026-11-30T08:59:59Z","token":"ya29.gke-token"}}""");
        stderr.ToString().ShouldBeEmpty();
    }

    [Fact]
    public async Task Command_Refusal_PrintsOneDiagnosisLine_WithoutTheKey()
    {
        var google = new FakeAws().Respond(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"Invalid JWT Signature."}""");
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var keyJson = KeyJson(_rsa);
        var env = Env(keyJson);
        var handler = new KubeCredentialCliCommandHandler(KubeCredentialProviders.Credentials(google.Client(), new FixedClock(Now)), stdout, stderr, () => env);

        var exit = await handler.ExecuteAsync(new[] { "kube-credential", "--provider=gcp-gke" }, CancellationToken.None);

        exit.ShouldBe(1);
        stdout.ToString().ShouldBeEmpty();
        stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Single().ShouldStartWith("DIAGNOSIS: Squid's gcp-gke credential plugin could not get a Kubernetes token: Google rejected the key's signature: invalid_grant");
        stderr.ToString().ShouldNotContain("PRIVATE KEY");
        stderr.ToString().ShouldNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(keyJson)));
    }

    [Fact]
    public void ProviderName_IsPinned_TheScriptsAndKubeconfigsNameIt()
    {
        GcpGkeCredentialProvider.ProviderName.ShouldBe("gcp-gke");
        GoogleServiceAccount.KeyVariable.ShouldBe("GOOGLE_SERVICE_ACCOUNT_KEY");
        KubeCredentialProviders.Credentials().Select(p => p.Name).ShouldContain("gcp-gke");
        KubeCredentialProviders.Clusters().Select(p => p.Name).ShouldContain("gcp-gke");
    }
}
