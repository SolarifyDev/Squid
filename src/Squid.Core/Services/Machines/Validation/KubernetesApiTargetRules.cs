using System.Text.Json;
using FluentValidation.Results;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Core.Services.Machines.Validation;

/// <summary>
/// The checks of a Kubernetes API target's connection settings that need nothing but the settings themselves. Each failure
/// names the field it is about, so a form can show it next to that field.
/// </summary>
public static class KubernetesApiTargetRules
{
    // AWS and Azure and Google accounts log in through their cloud's CLI, which needs to know which cluster to ask for.
    private static readonly Dictionary<AccountType, KubernetesApiEndpointProviderType> CloudAccountProviders = new()
    {
        [AccountType.AmazonWebServicesAccount] = KubernetesApiEndpointProviderType.AwsEks,
        [AccountType.AmazonWebServicesRoleAccount] = KubernetesApiEndpointProviderType.AwsEks,
        [AccountType.AmazonWebServicesOidcAccount] = KubernetesApiEndpointProviderType.AwsEks,
        [AccountType.AzureServicePrincipal] = KubernetesApiEndpointProviderType.AzureAks,
        [AccountType.AzureOidc] = KubernetesApiEndpointProviderType.AzureAks,
        [AccountType.GoogleCloudAccount] = KubernetesApiEndpointProviderType.GcpGke
    };

    // Accounts that log in to any cluster directly, whatever cloud it runs in.
    private static readonly HashSet<AccountType> DirectAccounts = new() { AccountType.Token, AccountType.UsernamePassword, AccountType.ClientCertificate };

    public static IEnumerable<ValidationFailure> CheckClusterUrl(string clusterUrl, KubernetesApiEndpointProviderType providerType)
    {
        if (string.IsNullOrWhiteSpace(clusterUrl))
        {
            if (!KubernetesApiAuthentication.ProviderSuppliesClusterUrl(providerType))
                yield return Failure("ClusterUrl", "Enter the cluster's API server URL, for example https://my-cluster.example.com:6443.");
        }
        else if (!Uri.TryCreate(clusterUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            yield return Failure("ClusterUrl", $"'{clusterUrl}' is not a valid http(s) URL.");
    }

    // Only the cloud's own account signs in through its CLI; a token or certificate on an AKS/GKE target still needs the URL.
    public static IEnumerable<ValidationFailure> CheckClusterUrlSupplier(string clusterUrl, KubernetesApiEndpointProviderType providerType, AccountType? accountType)
    {
        if (!string.IsNullOrWhiteSpace(clusterUrl) || !KubernetesApiAuthentication.ProviderSuppliesClusterUrl(providerType)) yield break;

        if (accountType == null || !CloudAccountProviders.TryGetValue(accountType.Value, out var provider) || provider != providerType)
            yield return Failure("ClusterUrl", $"Enter the cluster's API server URL: only a {providerType} cloud account reads it from the cloud.");
    }

    public static IEnumerable<ValidationFailure> CheckAccountType(AccountType accountType, KubernetesApiEndpointProviderType providerType)
    {
        if (DirectAccounts.Contains(accountType)) yield break;

        if (!CloudAccountProviders.TryGetValue(accountType, out var needed))
            yield return Failure("ResourceReferences", $"A {accountType} account cannot log in to a Kubernetes cluster. Use a token, username/password, client certificate or cloud account.");
        else if (needed != providerType)
            yield return Failure("ProviderType", $"A {accountType} account needs the cluster type {needed}; this target is set to {providerType}.");
    }

    // Something must log in: the pod's service account or the EKS instance role (no account needed), else an account or a client certificate.
    public static IEnumerable<ValidationFailure> CheckHasIdentity(KubernetesApiEndpointDto endpoint, bool hasAccountOrClientCertificate)
    {
        if (hasAccountOrClientCertificate || AuthenticatesWithoutAccount(endpoint)) yield break;

        yield return Failure("ResourceReferences", endpoint.ProviderType == KubernetesApiEndpointProviderType.AwsEks ? "Choose an account or a client certificate, or use the instance role of the machine Squid runs on." : "Choose an account or a client certificate, or use the service account of the pod Squid runs in.");
    }

    public static IEnumerable<ValidationFailure> CheckProviderConfig(KubernetesApiEndpointDto endpoint)
    {
        if (endpoint.ProviderType == KubernetesApiEndpointProviderType.None) return Array.Empty<ValidationFailure>();

        object config;

        try { config = KubernetesApiEndpointProviderConfigConverter.Deserialize(endpoint.ProviderType, endpoint.ProviderConfig); }
        catch (JsonException) { return new[] { Failure("ProviderConfig", "The cluster settings are not valid JSON.") }; }

        return config switch
        {
            KubernetesApiAwsEksConfig eks => CheckEks(eks, endpoint.ClusterUrl),
            KubernetesApiAzureAksConfig aks => CheckAks(aks),
            KubernetesApiGcpGkeConfig gke => CheckGke(gke),
            _ => new[] { Failure("ProviderConfig", $"Enter the {endpoint.ProviderType} cluster settings.") }
        };
    }

    public static IEnumerable<ValidationFailure> CheckProxy(KubernetesApiEndpointProxyConfig proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy?.Host)) yield break;

        if (!int.TryParse(proxy.Port, out var port) || port is < 1 or > 65535)
            yield return Failure("Proxy.Port", "Enter the proxy port, a number from 1 to 65535.");
    }

    // Settings that are not valid JSON are reported by CheckProviderConfig; here they just mean no instance role.
    public static bool AuthenticatesWithoutAccount(KubernetesApiEndpointDto endpoint)
    {
        try { return KubernetesApiAuthentication.ResolveAccountlessMethod(endpoint) != null; }
        catch (JsonException) { return false; }
    }

    // The region may be left out only when the deployment can read it from the Cluster URL, with the very same parser.
    private static IEnumerable<ValidationFailure> CheckEks(KubernetesApiAwsEksConfig eks, string clusterUrl)
    {
        if (string.IsNullOrWhiteSpace(eks.ClusterName))
            yield return Failure("ProviderConfig.ClusterName", "Enter the EKS cluster name.");

        if (string.IsNullOrWhiteSpace(eks.Region) && KubernetesApiAuthentication.AwsRegionFromClusterUrl(clusterUrl) == null)
            yield return Failure("ProviderConfig.Region", "Enter the AWS region; it cannot be read from a cluster URL that is not an https://<id>.<region>.eks.amazonaws.com address.");

        if (!string.IsNullOrWhiteSpace(eks.AssumeRoleArn) && !eks.AssumeRoleArn.StartsWith("arn:", StringComparison.Ordinal))
            yield return Failure("ProviderConfig.AssumeRoleArn", "The role to assume must be an ARN, for example arn:aws:iam::123456789012:role/deployer.");
    }

    private static IEnumerable<ValidationFailure> CheckAks(KubernetesApiAzureAksConfig aks)
    {
        if (string.IsNullOrWhiteSpace(aks.ClusterName))
            yield return Failure("ProviderConfig.ClusterName", "Enter the AKS cluster name.");

        if (string.IsNullOrWhiteSpace(aks.ResourceGroup))
            yield return Failure("ProviderConfig.ResourceGroup", "Enter the resource group the AKS cluster is in.");
    }

    private static IEnumerable<ValidationFailure> CheckGke(KubernetesApiGcpGkeConfig gke)
    {
        if (string.IsNullOrWhiteSpace(gke.ClusterName))
            yield return Failure("ProviderConfig.ClusterName", "Enter the GKE cluster name.");

        if (string.IsNullOrWhiteSpace(gke.Project))
            yield return Failure("ProviderConfig.Project", "Enter the Google Cloud project the cluster is in.");

        if (string.IsNullOrWhiteSpace(gke.Zone) && string.IsNullOrWhiteSpace(gke.Region))
            yield return Failure("ProviderConfig.Zone", "Enter the cluster's zone (zonal cluster) or region (regional cluster).");
    }

    internal static ValidationFailure Failure(string field, string message) => new(field, message);
}
