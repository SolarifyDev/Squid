namespace Squid.Calamari.Kubernetes.Credentials.Providers.GcpGke;

/// <summary>
/// <c>gcp-gke</c> cluster lookup, in place of <c>gcloud auth activate-service-account</c> + <c>gcloud container clusters
/// get-credentials</c>: the service account signs in, the Kubernetes Engine API describes the cluster (its endpoint and
/// CA), and the kubeconfig gcloud would write is written with its user running <c>kube-credential</c>. A cluster reachable
/// only through its DNS endpoint is answered with <see cref="GkeKubeconfig.DnsEndpointSignIn"/> and no kubeconfig, so the
/// script keeps gcloud for it exactly as before.
/// </summary>
public sealed class GkeClusterProvider(HttpClient http, TimeProvider clock) : IKubeClusterProvider
{
    public string Name => GcpGkeCredentialProvider.ProviderName;

    public async Task<KubeClusterConfig> GetKubeconfigAsync(KubeCredentialRequest request, CancellationToken ct)
    {
        var account = GoogleServiceAccount.From(request);
        var options = GkeClusterOptions.Parse(request);

        var token = await GoogleSignIn.TokenAsync(http, clock, account, ct).ConfigureAwait(false);
        var cluster = await GetClusterAsync(options, account, token.Token, ct).ConfigureAwait(false);

        if (cluster.IpEndpointsDisabled) return new KubeClusterConfig(GkeKubeconfig.DnsEndpointSignIn, null);

        return new KubeClusterConfig(GkeKubeconfig.GoogleOAuthSignIn, GkeKubeconfig.Build(cluster, options));
    }

    private async Task<GkeCluster> GetClusterAsync(GkeClusterOptions options, GoogleServiceAccount account, string token, CancellationToken ct)
    {
        try
        {
            return await new GkeClusterClient(http).GetClusterAsync(options, token, ct).ConfigureAwait(false);
        }
        catch (GkeApiException refused)
        {
            throw new KubeCredentialException($"{GkeClusterErrors.Explain(refused, options, account)} (Kubernetes Engine API said: {refused.Message})");
        }
        catch (Exception unreachable) when (unreachable is HttpRequestException || (unreachable is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw GoogleSignIn.Unreachable("the Kubernetes Engine API", GkeClusterClient.ClusterUri(options), $"describing {options.Describe()}", unreachable.Message);
        }
    }
}
