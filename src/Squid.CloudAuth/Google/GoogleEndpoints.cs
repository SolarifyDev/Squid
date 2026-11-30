namespace Squid.CloudAuth.Google;

/// <summary>The Google Cloud endpoints Squid signs in at and asks for GKE clusters.</summary>
public static class GoogleEndpoints
{
    /// <summary>Google's OAuth 2.0 token endpoint, the <c>token_uri</c> of every service account key Google issues.</summary>
    public const string DefaultTokenUri = "https://oauth2.googleapis.com/token";

    /// <summary>The Kubernetes Engine API, the service <c>gcloud container clusters get-credentials</c> asks for a cluster.</summary>
    public const string ContainerApi = "https://container.googleapis.com/";

    public const string DefaultUniverseDomain = "googleapis.com";

    /// <summary>
    /// The scopes <c>gke-gcloud-auth-plugin</c> asks a token for (its application default credentials mode, and the
    /// scopes gcloud gives a service account): cloud-platform to call Google Cloud, userinfo.email so GKE knows the caller
    /// by its service account email rather than its numeric id.
    /// </summary>
    public static readonly IReadOnlyList<string> GkeScopes = new[] { "https://www.googleapis.com/auth/cloud-platform", "https://www.googleapis.com/auth/userinfo.email" };

    /// <summary>An https endpoint on Google's own <c>googleapis.com</c> hosts.</summary>
    public static bool IsGoogleTokenUri(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps && parsed.Host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase);
}
