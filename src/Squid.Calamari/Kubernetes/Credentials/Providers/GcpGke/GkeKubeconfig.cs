using YamlDotNet.RepresentationModel;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.GcpGke;

/// <summary>
/// The kubeconfig <c>gcloud container clusters get-credentials</c> writes — cluster, context and user named
/// <c>gke_{project}_{location}_{cluster}</c>, the server <c>https://{endpoint}</c> (the private endpoint with
/// <c>--internal-ip</c>) and the cluster's CA — with the user running squid-calamari's <c>kube-credential</c> in place of
/// <c>gke-gcloud-auth-plugin</c>. A cluster whose control plane has no IP endpoint (DNS endpoint only) is answered with
/// <see cref="DnsEndpointSignIn"/> and no kubeconfig, so the script keeps gcloud for it.
/// </summary>
public static class GkeKubeconfig
{
    public const string GoogleOAuthSignIn = "google-oauth";
    public const string DnsEndpointSignIn = "dns-endpoint";

    /// <summary>The <c>kube-credential</c> command line kubectl runs: the key comes from the credential file.</summary>
    public static readonly IReadOnlyList<string> CredentialArgs = new[] { "kube-credential", $"--provider={GcpGkeCredentialProvider.ProviderName}" };

    public static string Build(GkeCluster cluster, GkeClusterOptions options)
    {
        var name = KubeconfigExecUser.Quoted(options.KubeconfigName);
        var clusterNode = new YamlMappingNode { { "certificate-authority-data", KubeconfigExecUser.Quoted(CaCertificate(cluster, options)) }, { "server", KubeconfigExecUser.Quoted(Server(cluster, options)) } };
        var context = new YamlMappingNode { { "cluster", name }, { "user", name } };
        var root = new YamlMappingNode
        {
            { "apiVersion", "v1" },
            { "kind", "Config" },
            { "clusters", new YamlSequenceNode(new YamlMappingNode { { "name", name }, { "cluster", clusterNode } }) },
            { "contexts", new YamlSequenceNode(new YamlMappingNode { { "name", name }, { "context", context } }) },
            { "current-context", name },
            { "users", new YamlSequenceNode(new YamlMappingNode { { "name", name }, { "user", KubeconfigExecUser.Node(options.ExecCommand, CredentialArgs, options.CredentialFile) } }) }
        };

        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(root)).Save(writer, assignAnchors: false);

        return writer.ToString();
    }

    /// <summary>The API server address gcloud writes, or why the cluster has none for this target (gcloud's own checks).</summary>
    public static string Server(GkeCluster cluster, GkeClusterOptions options)
    {
        if (!options.InternalIp) return "https://" + (cluster.Endpoint ?? throw new KubeCredentialException($"{options.Describe()} has no endpoint (status {cluster.Status ?? "unknown"}). If the cluster is still being created, wait until it is RUNNING."));

        if (!cluster.IsPrivateCluster)
            throw new KubeCredentialException($"{options.Describe()} is not a private cluster, but the target uses the cluster's internal IP. Turn off 'Use cluster internal IP' on the target.");

        return "https://" + (cluster.PrivateEndpoint ?? throw new KubeCredentialException($"{options.Describe()} has no private endpoint (status {cluster.Status ?? "unknown"}). If the cluster is still being created, wait until it is RUNNING."));
    }

    private static string CaCertificate(GkeCluster cluster, GkeClusterOptions options)
    {
        var ca = cluster.CaCertificate ?? throw new KubeCredentialException($"{options.Describe()} has no cluster CA certificate (masterAuth.clusterCaCertificate), so kubectl could not verify it.");

        try
        {
            Convert.FromBase64String(ca);

            return ca;
        }
        catch (FormatException)
        {
            throw new KubeCredentialException($"the Kubernetes Engine API answered with a cluster CA certificate for {options.Describe()} that is not base64.");
        }
    }
}
