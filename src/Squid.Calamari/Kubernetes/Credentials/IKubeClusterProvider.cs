namespace Squid.Calamari.Kubernetes.Credentials;

/// <summary>
/// Gets the kubeconfig of a cloud cluster whose address, certificate authority and sign-in method only the cloud knows (the
/// role <c>az aks get-credentials</c> plays), with its user switched to squid-calamari's <c>kube-credential</c> when the
/// cluster signs users in through the cloud's identity. A cloud whose clusters the target fully describes does not implement it.
/// </summary>
public interface IKubeClusterProvider : IKubeProvider
{
    Task<KubeClusterConfig> GetKubeconfigAsync(KubeCredentialRequest request, CancellationToken ct);
}

/// <param name="SignIn">How the cluster signs users in, e.g. <c>microsoft-entra-id</c> or <c>local-accounts</c>; the script's next step depends on it.</param>
/// <param name="Kubeconfig">The kubeconfig to write, or null when the cluster signs in some way squid-calamari does not (the script then keeps the cloud's CLI).</param>
public sealed record KubeClusterConfig(string SignIn, string Kubeconfig);
