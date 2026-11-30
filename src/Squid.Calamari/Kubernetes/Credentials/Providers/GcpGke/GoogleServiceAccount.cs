using Squid.CloudAuth.Google;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.GcpGke;

/// <summary>
/// The Google Cloud service account a GKE credential signs in as: its JSON key, read from <see cref="KeyVariable"/> (the
/// credential file the kubeconfig names) and no other variable, so nothing in the server's environment can change who
/// signs in. It signs in at the key's <c>token_uri</c> (Google's default when the key names none), as gcloud does.
/// </summary>
public sealed record GoogleServiceAccount(GoogleServiceAccountKey Key, string TokenUri)
{
    public const string KeyVariable = "GOOGLE_SERVICE_ACCOUNT_KEY";

    public static GoogleServiceAccount From(KubeCredentialRequest request)
    {
        var json = request.Env(KeyVariable) ?? throw new KubeCredentialException($"the service account's JSON key ({KeyVariable}) was not passed to the credential plugin.");
        var key = GoogleServiceAccountKey.Read(json) ?? throw new KubeCredentialException("the Google Cloud account's JSON key is not a JSON object. Upload the service account's JSON key file as Google Cloud created it.");

        if (!key.IsServiceAccount)
            throw new KubeCredentialException($"the Google Cloud account's JSON key is not a service account key (type '{key.Type}'): squid-calamari signs in with a service account key's client_email and private_key.");

        return new GoogleServiceAccount(key, ValidTokenUri(key.TokenUri ?? GoogleEndpoints.DefaultTokenUri));
    }

    public Uri TokenEndpoint => new(TokenUri);

    public string Describe() => $"service account {Key.ClientEmail}";

    private static string ValidTokenUri(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? value : throw new KubeCredentialException($"the JSON key's token_uri '{value}' is not an absolute https URL.");
}
