using System.Globalization;
using System.Text.Json;

namespace Squid.CloudAuth.Google;

public sealed record GoogleAccessToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>
/// Exchanges a signed JWT bearer assertion (<see cref="GoogleJwtBearer"/>) for an access token at a Google token endpoint
/// (https://developers.google.com/identity/protocols/oauth2/service-account#httprest). A refusal throws
/// <see cref="GoogleServiceException"/>; an unreachable endpoint throws the transport's exception.
/// </summary>
public sealed class GoogleTokenClient(HttpClient http, TimeProvider clock = null)
{
    /// <summary>The access token, valid for Google's <c>expires_in</c> from the request.</summary>
    public async Task<GoogleAccessToken> RequestTokenAsync(Uri tokenUri, string assertion, CancellationToken ct)
    {
        var requestedAt = (clock ?? TimeProvider.System).GetUtcNow();

        var json = await PostAsync(tokenUri, assertion, ct).ConfigureAwait(false);

        return ReadToken(json, requestedAt);
    }

    private async Task<string> PostAsync(Uri tokenUri, string assertion, CancellationToken ct)
    {
        using var response = await http.PostAsync(tokenUri, new FormUrlEncodedContent(GoogleJwtBearer.Form(assertion)), ct).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode) throw GoogleServiceException.FromTokenResponse(json);

        return json;
    }

    private static GoogleAccessToken ReadToken(string json, DateTimeOffset requestedAt)
    {
        var root = ParseObject(json);
        var token = root.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;

        if (string.IsNullOrEmpty(token)) throw new GoogleServiceException("unknown", "Google answered without an access_token.");

        return new GoogleAccessToken(token, requestedAt.AddSeconds(ExpiresInSeconds(root)));
    }

    // The token's lifetime in seconds (Google sends a number; a string is read too).
    private static long ExpiresInSeconds(JsonElement root)
    {
        if (!root.TryGetProperty("expires_in", out var value)) throw new GoogleServiceException("unknown", "Google answered without expires_in.");

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) && seconds > 0) return seconds;
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out seconds) && seconds > 0) return seconds;

        throw new GoogleServiceException("unknown", $"Google answered with an invalid expires_in: {value.GetRawText()}.");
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
            throw new GoogleServiceException("unknown", "Google answered with a token response that is not a JSON object.");
        }
    }
}
