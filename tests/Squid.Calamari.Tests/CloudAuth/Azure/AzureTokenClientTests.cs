using System.Net;
using System.Net.Http;
using System.Web;
using Microsoft.Identity.Client;
using Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;
using Squid.CloudAuth.Azure;

namespace Squid.Calamari.Tests.CloudAuth.Azure;

/// <summary>
/// The Microsoft Entra ID client credentials request Squid sends (squid-calamari's AKS plugin and the server's Azure
/// account test), pinned field by field and compared with MSAL — Microsoft's own client, the library azidentity and
/// kubelogin are built on the protocol of — sending the same sign-in to the same captured transport.
/// </summary>
public class AzureTokenClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    private const string TokenResponse = """{"token_type":"Bearer","expires_in":3599,"ext_expires_in":3599,"access_token":"eyJ.access.token"}""";

    private static Dictionary<string, string> FormOf(string body)
    {
        var parsed = HttpUtility.ParseQueryString(body);

        return parsed.AllKeys.ToDictionary(k => k, k => parsed[k]);
    }

    // === The request ===

    [Theory]
    [InlineData("AzureCloud", "https://login.microsoftonline.com/tenant-1/oauth2/v2.0/token")]
    [InlineData("AzureChinaCloud", "https://login.chinacloudapi.cn/tenant-1/oauth2/v2.0/token")]
    [InlineData("AzureUSGovernment", "https://login.microsoftonline.us/tenant-1/oauth2/v2.0/token")]
    public async Task ClientSecret_PostsTheGrantToTheTenantsTokenEndpointOfTheCloud(string cloud, string expectedEndpoint)
    {
        var entra = new FakeAws().Respond(HttpStatusCode.OK, TokenResponse);

        await new AzureTokenClient(entra.Client(), AzureClouds.Find(cloud).AuthorityHost, new FixedClock(Now)).RequestTokenAsync(AzureClientCredential.WithSecret("tenant-1", "client-1", "s3cret/+="), "6dae42f8-4368-4678-94ff-3960e28e3630/.default", CancellationToken.None);

        var (request, body) = entra.Requests.Single();
        request.Method.ShouldBe(HttpMethod.Post);
        request.RequestUri!.ToString().ShouldBe(expectedEndpoint);
        request.Content!.Headers.ContentType!.MediaType.ShouldBe("application/x-www-form-urlencoded");
        request.Headers.Authorization.ShouldBeNull("the client secret travels in the form, never as a header");
        body.ShouldBe("client_secret=s3cret%2F%2B%3D&client_id=client-1&scope=6dae42f8-4368-4678-94ff-3960e28e3630%2F.default&grant_type=client_credentials");
    }

    [Fact]
    public async Task FederatedToken_IsTheClientAssertion_OfTypeJwtBearer_AndNoSecretIsSent()
    {
        var entra = new FakeAws().Respond(HttpStatusCode.OK, TokenResponse);

        await new AzureTokenClient(entra.Client(), AzureClouds.Public.AuthorityHost).RequestTokenAsync(AzureClientCredential.WithFederatedToken("tenant-1", "client-1", "eyJ.federated.jwt"), "https://management.azure.com/.default", CancellationToken.None);

        var form = FormOf(entra.Requests.Single().Body);
        form.ShouldBe(new Dictionary<string, string> { ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer", ["client_assertion"] = "eyJ.federated.jwt", ["client_id"] = "client-1", ["scope"] = "https://management.azure.com/.default", ["grant_type"] = "client_credentials" });
    }

    [Fact]
    public void TokenEndpoint_EscapesTheTenant_AndToleratesAnAuthorityHostWithoutTrailingSlash()
    {
        new AzureTokenClient(new HttpClient(), new Uri("https://login.microsoftonline.com")).TokenEndpoint("contoso.onmicrosoft.com").ToString().ShouldBe("https://login.microsoftonline.com/contoso.onmicrosoft.com/oauth2/v2.0/token");
        new AzureTokenClient(new HttpClient(), new Uri("http://127.0.0.1:5000")).TokenEndpoint("a/b").AbsoluteUri.ShouldBe("http://127.0.0.1:5000/a%2Fb/oauth2/v2.0/token");
    }

    // === The answer ===

    [Theory]
    [InlineData("""{"access_token":"t","expires_in":3599}""", 3599)]
    [InlineData("""{"access_token":"t","expires_in":"4799"}""", 4799)]
    [InlineData("""{"access_token":"t","expires_in":60,"expires_on":"1"}""", 60)]
    public async Task ExpiresAt_IsTheRequestTimePlusExpiresIn(string response, int seconds)
    {
        var entra = new FakeAws().Respond(HttpStatusCode.OK, response);

        var token = await new AzureTokenClient(entra.Client(), AzureClouds.Public.AuthorityHost, new FixedClock(Now)).RequestTokenAsync(AzureClientCredential.WithSecret("t", "c", "s"), "x/.default", CancellationToken.None);

        token.Token.ShouldBe("t");
        token.ExpiresAt.ShouldBe(Now.AddSeconds(seconds));
    }

    [Theory]
    [InlineData("""{"expires_in":3599}""", "Microsoft Entra ID answered without an access_token.")]
    [InlineData("""{"access_token":"t"}""", "Microsoft Entra ID answered without expires_in.")]
    [InlineData("""{"access_token":"t","expires_in":0}""", "Microsoft Entra ID answered with an invalid expires_in: 0.")]
    [InlineData("""{"access_token":"t","expires_in":"soon"}""", "Microsoft Entra ID answered with an invalid expires_in: \"soon\".")]
    [InlineData("<html>proxy</html>", "Microsoft Entra ID answered with a token response that is not a JSON object.")]
    [InlineData("[]", "Microsoft Entra ID answered with a token response that is not a JSON object.")]
    public async Task MalformedSuccess_IsRefusedWithWhatWasMissing(string response, string expected)
    {
        var entra = new FakeAws().Respond(HttpStatusCode.OK, response);

        var refused = await Should.ThrowAsync<AzureServiceException>(() => new AzureTokenClient(entra.Client(), AzureClouds.Public.AuthorityHost).RequestTokenAsync(AzureClientCredential.WithSecret("t", "c", "s"), "x/.default", CancellationToken.None));

        refused.Description.ShouldBe(expected);
    }

    [Theory]
    [InlineData("""{"error":"invalid_client","error_description":"AADSTS7000215: Invalid client secret provided.\r\nTrace ID: 1"}""", "AADSTS7000215", "Azure rejected the client secret: AADSTS7000215 — the secret is wrong. Use the secret's value, not its id.")]
    [InlineData("""{"error":"invalid_client","error_description":"AADSTS7000222: The provided client secret keys are expired."}""", "AADSTS7000222", "Azure rejected the client secret: AADSTS7000222 — the secret has expired.")]
    [InlineData("""{"error":"invalid_request","error_description":"AADSTS90002: Tenant 'x' not found."}""", "AADSTS90002", "Azure does not know this tenant: AADSTS90002 — check the tenant id.")]
    [InlineData("""{"error":"invalid_client","error_description":"AADSTS700024: Client assertion is not within its valid time range."}""", "AADSTS700024", "Azure rejected the federated token: AADSTS700024 — it has expired or does not match the application's federated credential.")]
    [InlineData("""{"error":"unauthorized_client","error_description":"AADSTS7000112: Application 'c' is disabled."}""", "AADSTS7000112", "Azure refused the sign-in: AADSTS7000112: Application 'c' is disabled.")]
    [InlineData("<html>bad gateway</html>", "unknown", "Azure refused the sign-in: <html>bad gateway</html>")]
    [InlineData("[]", "unknown", "Azure refused the sign-in: []")]
    public async Task Refusal_CarriesTheAadstsCode_AndItsExplanation(string response, string code, string explanation)
    {
        var entra = new FakeAws().Respond(HttpStatusCode.BadRequest, response);

        var refused = await Should.ThrowAsync<AzureServiceException>(() => new AzureTokenClient(entra.Client(), AzureClouds.Public.AuthorityHost).RequestTokenAsync(AzureClientCredential.WithSecret("t", "c", "s"), "x/.default", CancellationToken.None));

        refused.Code.ShouldBe(code);
        refused.Explanation.ShouldBe(explanation);
        refused.Message.ShouldNotContain("\n");
    }

    [Fact]
    public async Task Unreachable_ThrowsTheTransportsException()
    {
        var entra = new FakeAws().Unreachable("Connection refused (login.microsoftonline.com:443)");

        await Should.ThrowAsync<HttpRequestException>(() => new AzureTokenClient(entra.Client(), AzureClouds.Public.AuthorityHost).RequestTokenAsync(AzureClientCredential.WithSecret("t", "c", "s"), "x/.default", CancellationToken.None));
    }

    [Fact]
    public async Task SignIn_OnlyNeedsASuccessStatus()
    {
        var entra = new FakeAws().Respond(HttpStatusCode.OK, "{}");

        await new AzureTokenClient(entra.Client(), AzureClouds.Public.AuthorityHost).SignInAsync(AzureClientCredential.WithSecret("t", "c", "s"), "x/.default", CancellationToken.None);

        entra.Requests.Count.ShouldBe(1);
    }

    // === Equivalence with MSAL ===

    public static IEnumerable<object[]> MsalCases() => AzureClouds.All.SelectMany(cloud => new[] { new object[] { cloud.Name, false }, new object[] { cloud.Name, true } });

    [Theory]
    [MemberData(nameof(MsalCases))]
    public async Task Request_IsTheOneMsalSends_ForEveryCloudAndCredentialKind(string cloudName, bool federated)
    {
        var cloud = AzureClouds.Find(cloudName);
        const string scope = "6dae42f8-4368-4678-94ff-3960e28e3630/.default";
        var credential = federated ? AzureClientCredential.WithFederatedToken("72f988bf-86f1-41af-91ab-2d7cd011db47", "11111111-2222-3333-4444-555555555555", "eyJ.federated.jwt") : AzureClientCredential.WithSecret("72f988bf-86f1-41af-91ab-2d7cd011db47", "11111111-2222-3333-4444-555555555555", "s3cret~value/+=");

        var ours = new FakeAws().Respond(HttpStatusCode.OK, TokenResponse);
        var token = await new AzureTokenClient(ours.Client(), cloud.AuthorityHost).RequestTokenAsync(credential, scope, CancellationToken.None);

        var msal = new FakeAws().Respond(HttpStatusCode.OK, TokenResponse);
        var reference = await MsalAppFor(cloud, credential, msal).AcquireTokenForClient(new[] { scope }).ExecuteAsync();

        var (msalRequest, msalBody) = msal.Requests.Single();
        var (ourRequest, ourBody) = ours.Requests.Single();

        ourRequest.RequestUri!.GetLeftPart(UriPartial.Path).ShouldBe(msalRequest.RequestUri!.GetLeftPart(UriPartial.Path));
        ourRequest.Method.ShouldBe(msalRequest.Method);

        // MSAL also asks for client_info (an account hint for user flows; Entra ID ignores it for client credentials).
        var msalForm = FormOf(msalBody).Where(f => f.Key != "client_info").ToDictionary(f => f.Key, f => f.Value);
        FormOf(ourBody).ShouldBe(msalForm, ignoreOrder: true);

        token.Token.ShouldBe(reference.AccessToken);
        (token.ExpiresAt - reference.ExpiresOn).Duration().ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    private static IConfidentialClientApplication MsalAppFor(AzureCloud cloud, AzureClientCredential credential, FakeAws transport)
    {
        var builder = ConfidentialClientApplicationBuilder.Create(credential.ClientId).WithAuthority(new Uri(cloud.AuthorityHost, credential.TenantId)).WithInstanceDiscovery(false).WithHttpClientFactory(new TransportFactory(transport));

        return (credential.UsesAssertion ? builder.WithClientAssertion(credential.ClientAssertion) : builder.WithClientSecret(credential.ClientSecret)).Build();
    }

    private sealed class TransportFactory(FakeAws transport) : IMsalHttpClientFactory
    {
        public HttpClient GetHttpClient() => transport.Client();
    }
}
