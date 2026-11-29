using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Transport;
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
        if (endpoint?.UsePodServiceAccount == true) return PodServiceAccountMethod;
        if (UsesAwsInstanceRole(endpoint)) return AwsInstanceRoleMethod;

        var account = context?.GetAccountData();

        if (account == null)
            throw new KubernetesAuthenticationNotConfiguredException(context?.TargetName);

        return account.AuthenticationAccountType.ToString();
    }

    public static string DescribeCredentials(string method, EndpointContext context) => method switch
    {
        PodServiceAccountMethod => "the service account of the pod Squid runs in",
        AwsInstanceRoleMethod => "the IAM role of the instance Squid runs on",
        _ => context?.GetAccountData()?.Source ?? $"a {method} account"
    };

    private static bool UsesAwsInstanceRole(KubernetesApiEndpointDto endpoint)
    {
        if (endpoint == null) return false;

        var providerConfig = KubernetesApiEndpointProviderConfigConverter.Deserialize(endpoint.ProviderType, endpoint.ProviderConfig);

        return providerConfig is KubernetesApiAwsEksConfig { UseInstanceRole: true };
    }
}
