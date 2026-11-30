using System.Globalization;
using System.Text.Json;

namespace Squid.CloudAuth.Azure;

public sealed record AzureAccessToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>
/// The Microsoft identity platform's OAuth 2.0 client credentials grant
/// (https://learn.microsoft.com/entra/identity-platform/v2-oauth2-client-creds-grant-flow): a POST of the application's
/// id, the scope and its client secret or client assertion to <c>{authority host}{tenant}/oauth2/v2.0/token</c>, the
/// request MSAL, azidentity and kubelogin send for a service principal. A refusal throws <see cref="AzureServiceException"/>;
/// an unreachable endpoint throws the transport's exception.
/// </summary>
public sealed class AzureTokenClient(HttpClient http, Uri authorityHost, TimeProvider clock = null)
{
    public const string GrantType = "client_credentials";
    public const string JwtBearerAssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";

    public Uri AuthorityHost { get; } = authorityHost.AbsoluteUri.EndsWith('/') ? authorityHost : new Uri(authorityHost.AbsoluteUri + "/");

    public Uri TokenEndpoint(string tenantId) => new(AuthorityHost, $"{Uri.EscapeDataString(tenantId ?? string.Empty)}/oauth2/v2.0/token");

    /// <summary>Signs in and returns the access token for <paramref name="scope"/>, valid for Entra ID's <c>expires_in</c> from the request.</summary>
    public async Task<AzureAccessToken> RequestTokenAsync(AzureClientCredential credential, string scope, CancellationToken ct)
    {
        var requestedAt = (clock ?? TimeProvider.System).GetUtcNow();

        var json = await PostAsync(credential, scope, ct).ConfigureAwait(false);

        return ReadToken(json, requestedAt);
    }

    /// <summary>Signs in and only proves Entra ID accepted the credential (the account's Test connection).</summary>
    public Task SignInAsync(AzureClientCredential credential, string scope, CancellationToken ct) => PostAsync(credential, scope, ct);

    /// <summary>The form fields of the token request, in the order they are sent.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Form(AzureClientCredential credential, string scope)
    {
        var secret = credential.UsesAssertion ? new[] { Field("client_assertion_type", JwtBearerAssertionType), Field("client_assertion", credential.ClientAssertion) } : new[] { Field("client_secret", credential.ClientSecret) };

        return secret.Concat(new[] { Field("client_id", credential.ClientId), Field("scope", scope), Field("grant_type", GrantType) }).ToList();
    }

    private async Task<string> PostAsync(AzureClientCredential credential, string scope, CancellationToken ct)
    {
        using var response = await http.PostAsync(TokenEndpoint(credential.TenantId), new FormUrlEncodedContent(Form(credential, scope)), ct).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode) throw AzureServiceException.FromTokenResponse(json);

        return json;
    }

    private static AzureAccessToken ReadToken(string json, DateTimeOffset requestedAt)
    {
        var root = ParseObject(json);
        var token = root.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;

        if (string.IsNullOrEmpty(token)) throw new AzureServiceException("unknown", "Microsoft Entra ID answered without an access_token.");

        return new AzureAccessToken(token, requestedAt.AddSeconds(ExpiresInSeconds(root)));
    }

    // The token's lifetime in seconds; the v2.0 endpoint sends a number, the v1.0 endpoint a string.
    private static long ExpiresInSeconds(JsonElement root)
    {
        if (!root.TryGetProperty("expires_in", out var value)) throw new AzureServiceException("unknown", "Microsoft Entra ID answered without expires_in.");

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) && seconds > 0) return seconds;
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out seconds) && seconds > 0) return seconds;

        throw new AzureServiceException("unknown", $"Microsoft Entra ID answered with an invalid expires_in: {value.GetRawText()}.");
    }

    private static JsonElement ParseObject(string json)
    {
        try
        {
            var root = JsonDocument.Parse(json).RootElement;

            return root.ValueKind == JsonValueKind.Object ? root : throw new JsonException();
        }
        catch (JsonException)
        {
            throw new AzureServiceException("unknown", "Microsoft Entra ID answered with a token response that is not a JSON object.");
        }
    }

    private static KeyValuePair<string, string> Field(string name, string value) => new(name, value);
}
