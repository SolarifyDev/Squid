namespace Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;

/// <summary>
/// <c>azure-aks</c>: the Microsoft Entra ID access token an AKS cluster with Entra ID sign-in accepts, the token
/// <c>kubelogin get-token --login spn</c> / <c>--login workloadidentity</c> gets: the application signs in with the client
/// credentials grant for the scope <c>{server id}/.default</c>, the cluster's Entra ID server application (named in the
/// kubeconfig AKS hands out). Valid until Entra ID's <c>expires_in</c>; kubectl asks again after that.
/// </summary>
public sealed class AzureAksCredentialProvider(HttpClient http, TimeProvider clock) : IKubeCredentialProvider
{
    public const string ProviderName = "azure-aks";

    public string Name => ProviderName;

    public async Task<KubeCredential> GetAsync(KubeCredentialRequest request, CancellationToken ct)
    {
        var identity = AzureAksIdentity.Parse(request);
        var serverId = AzureAksIdentity.Required(request, AzureAksIdentity.ServerIdOption);

        var token = await AzureSignIn.TokenAsync(http, clock, identity, request, ServerScope(serverId), ct).ConfigureAwait(false);

        return new KubeCredential(token.Token, token.ExpiresAt);
    }

    /// <summary>The scope kubelogin asks for: the server application id followed by <c>/.default</c>.</summary>
    public static string ServerScope(string serverId) => serverId + "/.default";
}
