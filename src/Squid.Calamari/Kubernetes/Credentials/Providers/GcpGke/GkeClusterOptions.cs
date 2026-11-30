namespace Squid.Calamari.Kubernetes.Credentials.Providers.GcpGke;

/// <summary>
/// Which GKE cluster <c>kube-cluster</c> describes — <c>--container-api</c> (the Kubernetes Engine API endpoint),
/// <c>--project</c>, <c>--location</c> (zone or region), <c>--cluster-name</c>, and <c>--internal-ip</c> for the cluster's
/// private endpoint (gcloud's <c>--internal-ip</c>) — and the squid-calamari kubectl runs for its tokens
/// (<c>--exec-command</c>), with the credential file the kubeconfig names for it.
/// </summary>
public sealed record GkeClusterOptions(Uri ContainerApi, string Project, string Location, string ClusterName, bool InternalIp, string ExecCommand, string CredentialFile)
{
    public const string ContainerApiOption = "--container-api";
    public const string ProjectOption = "--project";
    public const string LocationOption = "--location";
    public const string ClusterNameOption = "--cluster-name";
    public const string InternalIpOption = "--internal-ip";
    public const string ExecCommandOption = "--exec-command";

    public static GkeClusterOptions Parse(KubeCredentialRequest request)
    {
        var containerApi = ParseUrl(Required(request, ContainerApiOption));
        var credentialFile = request.Env(KubeCredentialRequest.CredentialFileVariable) ?? throw new KubeCredentialException($"{KubeCredentialRequest.CredentialFileVariable} is not set: kube-cluster names the credential file in the kubeconfig it writes.");

        return new GkeClusterOptions(containerApi, Required(request, ProjectOption), Required(request, LocationOption), Required(request, ClusterNameOption), request.Options.Any(o => o.Key == InternalIpOption), Required(request, ExecCommandOption), credentialFile);
    }

    /// <summary>The name gcloud gives the cluster, context and user it writes: <c>gke_{project}_{location}_{cluster}</c>.</summary>
    public string KubeconfigName => $"gke_{Project}_{Location}_{ClusterName}";

    public string Describe() => $"GKE cluster '{ClusterName}' in project '{Project}', location '{Location}'";

    private static string Required(KubeCredentialRequest request, string option) => request.Option(option) is { Length: > 0 } value ? value : throw new KubeCredentialException($"{option} is required.");

    private static Uri ParseUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? new Uri(uri.AbsoluteUri.TrimEnd('/') + "/") : throw new KubeCredentialException($"{ContainerApiOption} must be an absolute https URL, not '{value}'.");
}
