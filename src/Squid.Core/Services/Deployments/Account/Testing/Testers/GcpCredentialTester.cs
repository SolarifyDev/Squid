using System.Security.Cryptography;
using System.Text.Json;
using Squid.CloudAuth.Google;
using Squid.Core.Services.Http;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Account;

namespace Squid.Core.Services.Deployments.Account.Testing.Testers;

/// <summary>
/// Proves a Google Cloud service account key: reads the JSON key, signs a token request with its private key and exchanges
/// it at Google's token endpoint (the service-account flow gcloud uses). Google answers only for a live, enabled key. The
/// signing and the exchange are Squid.CloudAuth's, shared with squid-calamari's GKE plugin.
/// </summary>
public class GcpCredentialTester(ISquidHttpClientFactory httpClientFactory, TimeProvider clock = null) : IAccountCredentialTester
{
    public const string DefaultTokenUri = GoogleEndpoints.DefaultTokenUri;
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
        var form = new Dictionary<string, string> { ["grant_type"] = GoogleJwtBearer.GrantType, ["assertion"] = assertion };

        using var client = httpClientFactory.CreateClient();
        using var response = await client.PostAsync(key.TokenUri, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);

        if (response.IsSuccessStatusCode) return CredentialTestResults.Passed($"Google accepted the key of {key.ClientEmail}.", key.ClientEmail);

        var refused = GoogleServiceException.FromTokenResponse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));

        return CredentialTestResults.Failed(refused.Error == "invalid_grant" ? $"Google rejected the key: invalid_grant — {refused.Description}. The key may have been deleted or disabled, or the service account no longer exists." : $"Google refused the key: {refused.Error} — {refused.Description}", $"{refused.Error}: {refused.Description}");
    }

    internal sealed record ServiceAccountKey(string ClientEmail, string PrivateKey, string TokenUri);

    // Only Google's own token endpoints are called, whatever the key file says.
    internal static ServiceAccountKey ReadKey(string json)
    {
        var key = GoogleServiceAccountKey.Read(json);

        if (key?.IsServiceAccount != true) return null;

        return new ServiceAccountKey(key.ClientEmail, key.PrivateKey, GoogleEndpoints.IsGoogleTokenUri(key.TokenUri) ? key.TokenUri : DefaultTokenUri);
    }

    private static string SignAssertion(ServiceAccountKey key, DateTimeOffset now)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" });
        var claims = JsonSerializer.SerializeToUtf8Bytes(new { iss = key.ClientEmail, scope = Scope, aud = key.TokenUri, iat = now.ToUnixTimeSeconds(), exp = now.AddMinutes(10).ToUnixTimeSeconds() });

        return GoogleJwtBearer.Sign(key.PrivateKey, header, claims);
    }
}
