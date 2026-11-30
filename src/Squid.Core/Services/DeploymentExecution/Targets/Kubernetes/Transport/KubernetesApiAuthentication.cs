using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>
/// Single source of truth for how a KubernetesApi target authenticates. The kubectl-context
/// scripts branch on <see cref="ResolveMethod"/>, and the endpoint variables report the same
/// value, so the script and the variables can never disagree.
/// </summary>
public static class KubernetesApiAuthentication
{
    public const string PodServiceAccountMethod = "PodServiceAccount";
    public const string AwsInstanceRoleMethod = "AwsEc2InstanceRole";

    // Where Kubernetes mounts the pod's service account token and cluster CA.
    public const string PodServiceAccountDirectory = "/var/run/secrets/kubernetes.io/serviceaccount";

    public static string ResolveMethod(KubernetesApiEndpointDto endpoint, EndpointContext context)
    {
        var accountless = ResolveAccountlessMethod(endpoint);

        if (accountless != null) return accountless;

        var account = context?.GetAccountData();

        if (account == null)
            throw new KubernetesAuthenticationNotConfiguredException(context?.TargetName);

        return account.AuthenticationAccountType.ToString();
    }

    /// <summary>The method of a target that authenticates without an account (the pod's service account, the EKS instance role), or null.</summary>
    public static string ResolveAccountlessMethod(KubernetesApiEndpointDto endpoint)
    {
        if (endpoint?.UsePodServiceAccount == true) return PodServiceAccountMethod;
        if (UsesAwsInstanceRole(endpoint)) return AwsInstanceRoleMethod;

        return null;
    }

    // `az aks get-credentials` / `gcloud container clusters get-credentials` write the server URL themselves.
    public static bool ProviderSuppliesClusterUrl(KubernetesApiEndpointProviderType providerType) => providerType is KubernetesApiEndpointProviderType.AzureAks or KubernetesApiEndpointProviderType.GcpGke;

    public static string DescribeCredentials(string method, EndpointContext context) => method switch
    {
        PodServiceAccountMethod => "the service account of the pod Squid runs in",
        AwsInstanceRoleMethod => "the IAM role of the instance Squid runs on",
        _ => context?.GetAccountData()?.Source ?? $"a {method} account"
    };

    // Same pattern Calamari uses (AwsCliAuth.GetEksClusterRegion): https://<id>[.<shard>].<region>.eks.amazonaws.com
    private static readonly Regex EksClusterUrlRegion = new(@"^https:\/\/[^.]+(?:\.[^.]+)?\.([a-z0-9-]+)\.eks\.amazonaws\.com$", RegexOptions.Compiled);

    /// <summary>
    /// The region the EKS token is signed for: the region typed on the target, else the one in an
    /// EKS Cluster URL. The note (printed in the connection summary) says where a blank region came
    /// from, or warns when the typed region disagrees with the Cluster URL.
    /// </summary>
    public static (string Region, string Note) ResolveAwsRegion(string configuredRegion, string clusterUrl)
    {
        var urlRegion = AwsRegionFromClusterUrl(clusterUrl);

        if (string.IsNullOrWhiteSpace(configuredRegion))
            return (urlRegion, urlRegion == null ? null : $"Region {urlRegion} is not set on the target; it was taken from the Cluster URL.");

        if (urlRegion != null && !string.Equals(urlRegion, configuredRegion.Trim(), StringComparison.OrdinalIgnoreCase))
            return (configuredRegion, $"Warning: the target's region '{configuredRegion}' differs from the region in the Cluster URL ('{urlRegion}'). The token is signed for '{configuredRegion}'; if the cluster runs in '{urlRegion}', fix the region on the target.");

        return (configuredRegion, null);
    }

    public static string AwsRegionFromClusterUrl(string clusterUrl)
    {
        var match = EksClusterUrlRegion.Match(clusterUrl?.Trim() ?? string.Empty);

        return match.Success ? match.Groups[1].Value : null;
    }

    private static bool UsesAwsInstanceRole(KubernetesApiEndpointDto endpoint)
    {
        if (endpoint == null) return false;

        var providerConfig = KubernetesApiEndpointProviderConfigConverter.Deserialize(endpoint.ProviderType, endpoint.ProviderConfig);

        return providerConfig is KubernetesApiAwsEksConfig { UseInstanceRole: true };
    }
}
