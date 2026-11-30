namespace Squid.Calamari.Kubernetes.Credentials.Providers.GcpGke;

/// <summary>
/// <c>gcp-gke</c>: the Google OAuth 2.0 access token a GKE cluster accepts, the token <c>gke-gcloud-auth-plugin</c> gets
/// from gcloud for an activated service account key: the key signs a JWT bearer assertion for the cloud-platform and
/// userinfo.email scopes and exchanges it at its token endpoint. Valid until Google's <c>expires_in</c>; kubectl asks
/// again after that.
/// </summary>
public sealed class GcpGkeCredentialProvider(HttpClient http, TimeProvider clock) : IKubeCredentialProvider
{
    public const string ProviderName = "gcp-gke";

    public string Name => ProviderName;

    public async Task<KubeCredential> GetAsync(KubeCredentialRequest request, CancellationToken ct)
    {
        var token = await GoogleSignIn.TokenAsync(http, clock, GoogleServiceAccount.From(request), ct).ConfigureAwait(false);

        return new KubeCredential(token.Token, token.ExpiresAt);
    }
}
