using System.Text.Json;

namespace Squid.CloudAuth.Google;

/// <summary>
/// A Google Cloud credential JSON file as the Cloud Console and <c>gcloud iam service-accounts keys create</c> write it: its
/// <c>type</c> (<c>service_account</c> for a service account key; <c>external_account</c> for workload identity federation,
/// <c>authorized_user</c>, ...), and for a service account key its <c>client_email</c>, PEM <c>private_key</c>,
/// <c>private_key_id</c>, <c>token_uri</c> and <c>universe_domain</c>. Fields that are absent or not strings are null.
/// </summary>
public sealed record GoogleServiceAccountKey(string Type, string ClientEmail, string PrivateKey, string PrivateKeyId, string TokenUri, string UniverseDomain)
{
    public const string ServiceAccountType = "service_account";

    /// <summary>The key, or null when the text is not a JSON object.</summary>
    public static GoogleServiceAccountKey Read(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            var root = JsonDocument.Parse(json).RootElement;

            return root.ValueKind == JsonValueKind.Object ? new GoogleServiceAccountKey(Text(root, "type"), Text(root, "client_email"), Text(root, "private_key"), Text(root, "private_key_id"), Text(root, "token_uri"), Text(root, "universe_domain")) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A service account key with what signing needs: its email and private key.</summary>
    public bool IsServiceAccount => Type == ServiceAccountType && !string.IsNullOrEmpty(ClientEmail) && !string.IsNullOrEmpty(PrivateKey);

    /// <summary>
    /// A service account key of Google's own cloud: it signs in at a Google token endpoint (or names none, so Google's
    /// default) in the <c>googleapis.com</c> universe (or names none). A key of another universe or token endpoint is not.
    /// </summary>
    public bool IsGoogleServiceAccount => IsServiceAccount && (TokenUri == null || GoogleEndpoints.IsGoogleTokenUri(TokenUri)) && (UniverseDomain == null || UniverseDomain == GoogleEndpoints.DefaultUniverseDomain);

    private static string Text(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
