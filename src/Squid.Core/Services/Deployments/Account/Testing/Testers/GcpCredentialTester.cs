using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.Http;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Account;

namespace Squid.Core.Services.Deployments.Account.Testing.Testers;

/// <summary>
/// Proves a Google Cloud service account key: reads the JSON key, signs a token request with its private key and exchanges
/// it at Google's token endpoint (the service-account flow gcloud uses). Google answers only for a live, enabled key.
/// </summary>
public class GcpCredentialTester(ISquidHttpClientFactory httpClientFactory, TimeProvider clock = null) : IAccountCredentialTester
{
    public const string DefaultTokenUri = "https://oauth2.googleapis.com/token";
    private const string Scope = "https://www.googleapis.com/auth/cloud-platform";

    public bool CanTest(AccountType accountType) => accountType == AccountType.GoogleCloudAccount;

    public async Task<ConnectionTestResult> TestAsync(object credentials, CancellationToken ct)
    {
        var key = ReadKey((credentials as GcpCredentials)?.JsonKey);

        if (key == null) return CredentialTestResults.Failed("The JSON key is not a Google Cloud service account key: it needs type \"service_account\", client_email and private_key.");

        string assertion;

        try { assertion = SignAssertion(key, (clock ?? TimeProvider.System).GetUtcNow()); }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException) { return CredentialTestResults.Failed("The private key in the JSON key cannot be read: it is damaged or not a PEM RSA key."); }

        return await ExchangeAsync(key, assertion, ct).ConfigureAwait(false);
    }

    private async Task<ConnectionTestResult> ExchangeAsync(ServiceAccountKey key, string assertion, CancellationToken ct)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = assertion };

        using var client = httpClientFactory.CreateClient();
        using var response = await client.PostAsync(key.TokenUri, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);

        if (response.IsSuccessStatusCode) return CredentialTestResults.Passed($"Google accepted the key of {key.ClientEmail}.", key.ClientEmail);

        var (error, description) = ReadError(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));

        return CredentialTestResults.Failed(error == "invalid_grant" ? $"Google rejected the key: invalid_grant — {description}. The key may have been deleted or disabled, or the service account no longer exists." : $"Google refused the key: {error} — {description}", $"{error}: {description}");
    }

    internal sealed record ServiceAccountKey(string ClientEmail, string PrivateKey, string TokenUri);

    // Only Google's own token endpoints are called, whatever the key file says.
    internal static ServiceAccountKey ReadKey(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            var root = JsonDocument.Parse(json).RootElement;

            if (Text(root, "type") != "service_account" || string.IsNullOrEmpty(Text(root, "client_email")) || string.IsNullOrEmpty(Text(root, "private_key"))) return null;

            return new ServiceAccountKey(Text(root, "client_email"), Text(root, "private_key"), IsGoogleTokenUri(Text(root, "token_uri")) ? Text(root, "token_uri") : DefaultTokenUri);
        }
        catch (JsonException) { return null; }
    }

    private static bool IsGoogleTokenUri(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps && parsed.Host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase);

    private static string SignAssertion(ServiceAccountKey key, DateTimeOffset now)
    {
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { iss = key.ClientEmail, scope = Scope, aud = key.TokenUri, iat = now.ToUnixTimeSeconds(), exp = now.AddMinutes(10).ToUnixTimeSeconds() }));

        using var rsa = RSA.Create();
        rsa.ImportFromPem(key.PrivateKey);

        var signature = rsa.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        return $"{header}.{claims}.{Base64Url(signature)}";
    }

    private static (string Error, string Description) ReadError(string json)
    {
        try
        {
            var root = JsonDocument.Parse(json).RootElement;

            return (Text(root, "error") ?? "unknown", Text(root, "error_description") ?? string.Empty);
        }
        catch (JsonException) { return ("unknown", json); }
    }

    private static string Text(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
