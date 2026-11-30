using Squid.CloudAuth.Azure;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;

/// <summary>
/// Which AKS cluster <c>kube-cluster</c> fetches the kubeconfig of — <c>--resource-manager</c> (the cloud's Azure Resource
/// Manager endpoint), <c>--subscription-id</c>, <c>--resource-group</c>, <c>--cluster-name</c> — and the squid-calamari
/// kubectl runs for its tokens (<c>--exec-command</c>), with the credential file the kubeconfig names for it.
/// </summary>
public sealed record AksClusterOptions(Uri ResourceManager, string SubscriptionId, string ResourceGroup, string ClusterName, string ExecCommand, string CredentialFile)
{
    public const string ResourceManagerOption = "--resource-manager";
    public const string SubscriptionIdOption = "--subscription-id";
    public const string ResourceGroupOption = "--resource-group";
    public const string ClusterNameOption = "--cluster-name";
    public const string ExecCommandOption = "--exec-command";

    public static AksClusterOptions Parse(KubeCredentialRequest request)
    {
        var resourceManager = ParseUrl(AzureAksIdentity.Required(request, ResourceManagerOption));
        var credentialFile = request.Env(KubeCredentialRequest.CredentialFileVariable) ?? throw new KubeCredentialException($"{KubeCredentialRequest.CredentialFileVariable} is not set: kube-cluster names the credential file in the kubeconfig it writes.");

        return new AksClusterOptions(resourceManager, AzureAksIdentity.Required(request, SubscriptionIdOption), AzureAksIdentity.Required(request, ResourceGroupOption), AzureAksIdentity.Required(request, ClusterNameOption), AzureAksIdentity.Required(request, ExecCommandOption), credentialFile);
    }

    /// <summary>The scope of a token for this cloud's Azure Resource Manager: its endpoint followed by <c>/.default</c>.</summary>
    public string ResourceManagerScope => AzureClouds.DefaultScope(ResourceManager);

    public string Describe() => $"AKS cluster '{ClusterName}' in resource group '{ResourceGroup}' of subscription '{SubscriptionId}'";

    private static Uri ParseUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri : throw new KubeCredentialException($"{ResourceManagerOption} must be an absolute https URL, not '{value}'.");
}
