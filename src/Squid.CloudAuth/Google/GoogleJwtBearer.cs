using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Squid.CloudAuth.Google;

/// <summary>
/// The OAuth 2.0 JWT bearer grant (RFC 7523) a Google service account key signs in with: an RS256 JWT signed by the key's
/// private key — header <c>alg</c>, <c>typ</c>, <c>kid</c> (the key's id); claims <c>iss</c> (the service account),
/// <c>scope</c>, <c>aud</c> (the token endpoint), <c>exp</c>, <c>iat</c> — posted with <c>grant_type</c> to the token
/// endpoint. The same request google-auth (gcloud), Google.Apis.Auth and golang.org/x/oauth2 (gke-gcloud-auth-plugin)
/// send for a service account key: header and claims are written in golang.org/x/oauth2's order, <c>iat</c> is the
/// current time as google-auth and Google.Apis.Auth set it (golang.org/x/oauth2 backdates it by 10 seconds).
/// </summary>
public static class GoogleJwtBearer
{
    public const string GrantType = "urn:ietf:params:oauth:grant-type:jwt-bearer";

    /// <summary>How long an assertion is valid: the hour Google allows at most, as Google's own clients ask for.</summary>
    public static readonly TimeSpan AssertionLifetime = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The assertion for a token with <paramref name="scopes"/> from the token endpoint <paramref name="audience"/>, issued at <paramref name="now"/>.</summary>
    public static string ServiceAccountAssertion(GoogleServiceAccountKey key, string audience, IEnumerable<string> scopes, DateTimeOffset now)
    {
        var header = new JsonObject { ["alg"] = "RS256", ["typ"] = "JWT" };

        if (!string.IsNullOrEmpty(key.PrivateKeyId)) header["kid"] = key.PrivateKeyId;

        var claims = new JsonObject { ["iss"] = key.ClientEmail, ["scope"] = string.Join(' ', scopes), ["aud"] = audience, ["exp"] = now.Add(AssertionLifetime).ToUnixTimeSeconds(), ["iat"] = now.ToUnixTimeSeconds() };

        return Sign(key.PrivateKey, Encoding.UTF8.GetBytes(header.ToJsonString(Compact)), Encoding.UTF8.GetBytes(claims.ToJsonString(Compact)));
    }

    /// <summary>
    /// <c>base64url(header).base64url(claims).base64url(RS256 signature)</c> with the PEM private key. Throws
    /// <see cref="CryptographicException"/> or <see cref="ArgumentException"/> when the key is not a readable RSA key.
    /// </summary>
    public static string Sign(string privateKeyPem, byte[] header, byte[] claims)
    {
        var signingInput = $"{Base64Url(header)}.{Base64Url(claims)}";

        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);

        return $"{signingInput}.{Base64Url(rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
    }

    /// <summary>The form fields of the token request, in the order google-auth, Google.Apis.Auth and golang.org/x/oauth2 send them.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Form(string assertion) => new[] { new KeyValuePair<string, string>("assertion", assertion), new KeyValuePair<string, string>("grant_type", GrantType) };

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
