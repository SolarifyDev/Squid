namespace Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;

/// <summary>
/// <c>azure-aks</c> cluster lookup, in place of <c>az login</c> + <c>az aks get-credentials</c> + <c>kubelogin
/// convert-kubeconfig</c>: the application signs in for Azure Resource Manager, lists the cluster's user credentials (the
/// kubeconfig with the cluster's address and certificate authority), and each Entra ID user in it is switched to
/// <c>kube-credential</c>. A local-accounts cluster is answered with <see cref="AksKubeconfig.LocalAccountsSignIn"/> and no
/// kubeconfig, so the script keeps the Azure CLI for it exactly as before.
/// </summary>
public sealed class AksClusterProvider(HttpClient http, TimeProvider clock) : IKubeClusterProvider
{
    public string Name => AzureAksCredentialProvider.ProviderName;

    public async Task<KubeClusterConfig> GetKubeconfigAsync(KubeCredentialRequest request, CancellationToken ct)
    {
        var identity = AzureAksIdentity.Parse(request);
        var cluster = AksClusterOptions.Parse(request);

        var token = await AzureSignIn.TokenAsync(http, clock, identity, request, cluster.ResourceManagerScope, ct).ConfigureAwait(false);
        var kubeconfig = await ListClusterUserKubeconfigAsync(cluster, identity, token.Token, ct).ConfigureAwait(false);

        var switched = AksKubeconfig.SwitchEntraIdUsers(kubeconfig, cluster.ExecCommand, CredentialArgs(identity), cluster.CredentialFile);

        return switched == null ? new KubeClusterConfig(AksKubeconfig.LocalAccountsSignIn, null) : new KubeClusterConfig(AksKubeconfig.EntraIdSignIn, switched);
    }

    /// <summary>The <c>kube-credential</c> command line kubectl runs, up to each user's <c>--server-id</c>.</summary>
    public static IReadOnlyList<string> CredentialArgs(AzureAksIdentity identity) => new[] { "kube-credential", $"--provider={AzureAksCredentialProvider.ProviderName}" }.Concat(identity.Args()).ToList();

    private async Task<string> ListClusterUserKubeconfigAsync(AksClusterOptions cluster, AzureAksIdentity identity, string token, CancellationToken ct)
    {
        try
        {
            return await new AksManagementClient(http).ListClusterUserKubeconfigAsync(cluster, token, ct).ConfigureAwait(false);
        }
        catch (AksManagementException refused)
        {
            throw new KubeCredentialException($"{AksManagementErrors.Explain(refused, cluster, identity)} (Azure Resource Manager said: {refused.Message})");
        }
        catch (Exception unreachable) when (unreachable is HttpRequestException || (unreachable is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw AzureSignIn.Unreachable("Azure Resource Manager", AksManagementClient.ListClusterUserCredentialUri(cluster), $"listing the user credentials of {cluster.Describe()}", unreachable.Message);
        }
    }
}
