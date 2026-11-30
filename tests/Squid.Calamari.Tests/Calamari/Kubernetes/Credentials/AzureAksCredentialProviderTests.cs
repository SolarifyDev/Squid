using System.Net;
using System.Net.Http;
using System.Web;
using Squid.Calamari.Kubernetes.Credentials;
using Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;

namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

/// <summary>
/// The token <c>kube-credential --provider=azure-aks</c> gets for kubectl, for each login mode Squid's Azure accounts have
/// (client secret = kubelogin's <c>spn</c>, federated token = <c>workloadidentity</c>): one client credentials sign-in for
/// the cluster's server application, with the secret from the one variable the login names. Entra ID is a <see cref="FakeAws"/>.
/// </summary>
public class AzureAksCredentialProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    private const string ServerId = "6dae42f8-4368-4678-94ff-3960e28e3630";

    internal static readonly string[] SecretArgs = { "--provider=azure-aks", "--authority-host=https://login.microsoftonline.com/", "--tenant-id=tenant-1", "--client-id=client-1", "--login=spn", $"--server-id={ServerId}" };

    private static async Task<(KubeCredential Credential, FakeAws Entra)> GetAsync(FakeAws entra, Dictionary<string, string> env, params string[] args)
    {
        var provider = new AzureAksCredentialProvider(entra.Client(), new FixedClock(Now));

        return (await provider.GetAsync(KubeCredentialRequest.Parse(args, env), CancellationToken.None), entra);
    }

    private static FakeAws Entra(string token = "eyJ.aks.token", int expiresIn = 3599) => new FakeAws().Respond(HttpStatusCode.OK, $$"""{"token_type":"Bearer","expires_in":{{expiresIn}},"access_token":"{{token}}"}""");

    private static Dictionary<string, string> Form(FakeAws entra) { var f = HttpUtility.ParseQueryString(entra.Requests.Single().Body); return f.AllKeys.ToDictionary(k => k, k => f[k]); }

    [Fact]
    public async Task ClientSecret_SignsInForTheServerApplication_AndReturnsItsToken()
    {
        var (credential, entra) = await GetAsync(Entra(), new() { ["AZURE_CLIENT_SECRET"] = "s3cret" }, SecretArgs);

        credential.Token.ShouldBe("eyJ.aks.token");
        credential.ExpiresAt.ShouldBe(Now.AddSeconds(3599));
        entra.Requests.Single().Request.RequestUri!.ToString().ShouldBe("https://login.microsoftonline.com/tenant-1/oauth2/v2.0/token");
        Form(entra).ShouldBe(new Dictionary<string, string> { ["client_secret"] = "s3cret", ["client_id"] = "client-1", ["scope"] = $"{ServerId}/.default", ["grant_type"] = "client_credentials" });
    }

    [Fact]
    public async Task FederatedToken_SignsInWithTheTokenAsClientAssertion()
    {
        var args = SecretArgs.Select(a => a == "--login=spn" ? "--login=workloadidentity" : a).ToArray();

        var (_, entra) = await GetAsync(Entra(), new() { ["AZURE_FEDERATED_TOKEN"] = "eyJ.federated" }, args);

        Form(entra).ShouldBe(new Dictionary<string, string> { ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer", ["client_assertion"] = "eyJ.federated", ["client_id"] = "client-1", ["scope"] = $"{ServerId}/.default", ["grant_type"] = "client_credentials" });
    }

    [Theory]
    [InlineData("spn", "AZURE_FEDERATED_TOKEN", "client_secret", "the-secret")]
    [InlineData("workloadidentity", "AZURE_CLIENT_SECRET", "client_assertion", "the-federated-token")]
    public async Task OnlyTheVariableTheLoginNames_IsRead_SoAnAmbientAzureVariableCannotChangeWhoSignsIn(string login, string ambient, string expectedField, string expectedValue)
    {
        var env = new Dictionary<string, string> { ["AZURE_CLIENT_SECRET"] = "the-secret", ["AZURE_FEDERATED_TOKEN"] = "the-federated-token", [ambient] = "ambient-value-that-must-not-be-used" };
        env[login == "spn" ? "AZURE_CLIENT_SECRET" : "AZURE_FEDERATED_TOKEN"] = expectedValue;

        var (_, entra) = await GetAsync(Entra(), env, SecretArgs.Select(a => a == "--login=spn" ? $"--login={login}" : a).ToArray());

        Form(entra)[expectedField].ShouldBe(expectedValue);
        entra.Requests.Single().Body.ShouldNotContain("ambient-value-that-must-not-be-used");
    }

    [Fact]
    public async Task SecretFromTheCredentialFile_OverridesTheEnvironment()
    {
        var file = Path.Combine(Path.GetTempPath(), $"kube-cred-test-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(file, $"AZURE_CLIENT_SECRET={Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("from-file"))}\n");

        try
        {
            var (_, entra) = await GetAsync(Entra(), new() { ["AZURE_CLIENT_SECRET"] = "from-env", ["SQUID_KUBE_CREDENTIAL_FILE"] = file }, SecretArgs);

            Form(entra)["client_secret"].ShouldBe("from-file");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("https://login.chinacloudapi.cn/", "https://login.chinacloudapi.cn/tenant-1/oauth2/v2.0/token")]
    [InlineData("https://login.microsoftonline.us/", "https://login.microsoftonline.us/tenant-1/oauth2/v2.0/token")]
    [InlineData("http://127.0.0.1:5123", "http://127.0.0.1:5123/tenant-1/oauth2/v2.0/token")]
    public async Task AuthorityHost_IsWhereItSignsIn(string authorityHost, string expected)
    {
        var (_, entra) = await GetAsync(Entra(), new() { ["AZURE_CLIENT_SECRET"] = "s" }, SecretArgs.Select(a => a.StartsWith("--authority-host=") ? $"--authority-host={authorityHost}" : a).ToArray());

        entra.Requests.Single().Request.RequestUri!.ToString().ShouldBe(expected);
    }

    [Theory]
    [InlineData("--authority-host", "--authority-host is required.")]
    [InlineData("--tenant-id", "--tenant-id is required.")]
    [InlineData("--client-id", "--client-id is required.")]
    [InlineData("--login", "--login is required.")]
    [InlineData("--server-id", "--server-id is required.")]
    public async Task MissingOption_IsRefusedBeforeSigningIn(string option, string expected)
    {
        var entra = new FakeAws();

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(entra, new() { ["AZURE_CLIENT_SECRET"] = "s" }, SecretArgs.Where(a => !a.StartsWith(option + "=")).ToArray()));

        failure.Message.ShouldBe(expected);
        entra.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(new[] { "--login=devicecode" }, "--login must be spn (client secret) or workloadidentity (federated token), not 'devicecode'.")]
    [InlineData(new[] { "--authority-host=login.microsoftonline.com" }, "--authority-host must be an absolute https URL, not 'login.microsoftonline.com'.")]
    [InlineData(new[] { "--authority-host=ftp://login.microsoftonline.com/" }, "--authority-host must be an absolute https URL, not 'ftp://login.microsoftonline.com/'.")]
    public async Task MalformedOption_IsRefused(string[] overrides, string expected)
    {
        var args = SecretArgs.Where(a => !overrides.Any(o => a.StartsWith(o[..(o.IndexOf('=') + 1)]))).Concat(overrides).ToArray();

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(new FakeAws(), new() { ["AZURE_CLIENT_SECRET"] = "s" }, args));

        failure.Message.ShouldBe(expected);
    }

    [Theory]
    [InlineData("spn", "--login=spn signs in with AZURE_CLIENT_SECRET, but it was not passed to the credential plugin.")]
    [InlineData("workloadidentity", "--login=workloadidentity signs in with AZURE_FEDERATED_TOKEN, but it was not passed to the credential plugin.")]
    public async Task MissingSecret_IsRefusedBeforeSigningIn(string login, string expected)
    {
        var entra = new FakeAws();

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(entra, new() { ["AZURE_CLIENT_SECRET"] = "", ["AZURE_FEDERATED_TOKEN"] = "" }, SecretArgs.Select(a => a == "--login=spn" ? $"--login={login}" : a).ToArray()));

        failure.Message.ShouldBe(expected);
        entra.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Refusal_NamesTheCauseAndTheSignIn_WithoutTheSecret()
    {
        var entra = new FakeAws().Respond(HttpStatusCode.Unauthorized, """{"error":"invalid_client","error_description":"AADSTS7000215: Invalid client secret provided. Ensure the secret being sent in the request is the client secret value.\r\nTrace ID: 1"}""");

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(entra, new() { ["AZURE_CLIENT_SECRET"] = "wrong-secret" }, SecretArgs));

        failure.Message.ShouldBe($"Azure rejected the client secret: AADSTS7000215 — the secret is wrong. Use the secret's value, not its id. (while signing in application client-1 in tenant tenant-1 for {ServerId}/.default; Microsoft Entra ID said: AADSTS7000215: Invalid client secret provided. Ensure the secret being sent in the request is the client secret value.)");
        failure.Message.ShouldNotContain("wrong-secret");
    }

    [Fact]
    public async Task Unreachable_SaysCheckTheNetwork()
    {
        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(new FakeAws().Unreachable("Connection refused (login.microsoftonline.com:443)"), new() { ["AZURE_CLIENT_SECRET"] = "s" }, SecretArgs));

        failure.Message.ShouldBe($"Squid could not reach Microsoft Entra ID at https://login.microsoftonline.com/tenant-1/oauth2/v2.0/token while signing in application client-1 in tenant tenant-1 for {ServerId}/.default: Connection refused (login.microsoftonline.com:443). Check that the Squid server can reach Azure (proxy, firewall, DNS).");
    }

    [Fact]
    public async Task Timeout_SaysCheckTheNetwork_ButARealCancellationIsNotReworded()
    {
        var provider = new AzureAksCredentialProvider(new HttpClient(new HangingHandler()) { Timeout = TimeSpan.FromMilliseconds(200) }, TimeProvider.System);

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => provider.GetAsync(KubeCredentialRequest.Parse(SecretArgs, new Dictionary<string, string> { ["AZURE_CLIENT_SECRET"] = "s" }), CancellationToken.None));
        failure.Message.ShouldStartWith("Squid could not reach Microsoft Entra ID at https://login.microsoftonline.com/tenant-1/oauth2/v2.0/token while signing in application client-1 in tenant tenant-1");
        failure.Message.ShouldContain("HttpClient.Timeout of 0.2 seconds elapsing. Check that the Squid server can reach Azure");

        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var slowProvider = new AzureAksCredentialProvider(new HttpClient(new HangingHandler()), TimeProvider.System);

        await Should.ThrowAsync<OperationCanceledException>(() => slowProvider.GetAsync(KubeCredentialRequest.Parse(SecretArgs, new Dictionary<string, string> { ["AZURE_CLIENT_SECRET"] = "s" }), cancelled.Token));
    }

    [Fact]
    public void ServerScope_IsTheServerIdFollowedByDotDefault()
    {
        AzureAksCredentialProvider.ServerScope(ServerId).ShouldBe("6dae42f8-4368-4678-94ff-3960e28e3630/.default");
        AzureAksCredentialProvider.ProviderName.ShouldBe("azure-aks");
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
