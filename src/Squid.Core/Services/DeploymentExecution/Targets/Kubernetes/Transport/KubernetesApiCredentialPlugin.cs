using Squid.CloudAuth.Aws;
using Squid.CloudAuth.Azure;
using Squid.Message.Enums;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>
/// When the kubectl-context script makes squid-calamari kubectl's credential plugin (<c>squid-calamari kube-credential</c>)
/// instead of the cloud's CLI. Only when the server ships squid-calamari (the API image has it at <see cref="BundledPath"/>)
/// and it can sign for the authentication method and region / cloud; everywhere else the script keeps using the cloud CLI
/// exactly as before.
/// </summary>
public static class KubernetesApiCredentialPlugin
{
    /// <summary>Where Dockerfile.Api puts the self-contained squid-calamari (<c>COPY --from=build /calamari/ /squid/bin/</c>).</summary>
    public const string BundledPath = "/squid/bin/squid-calamari";

    // The EC2 instance role stays on the AWS CLI: its credentials come from the CLI's default chain (instance metadata,
    // container credentials, IRSA, profiles), which squid-calamari does not reimplement.
    private static readonly HashSet<string> NativeAwsMethods = new(StringComparer.Ordinal) { nameof(AccountType.AmazonWebServicesAccount), nameof(AccountType.AmazonWebServicesRoleAccount), nameof(AccountType.AmazonWebServicesOidcAccount) };

    // Squid's Azure accounts are service principals with a client secret or a federated token: both sign in natively.
    private static readonly HashSet<string> NativeAzureMethods = new(StringComparer.Ordinal) { nameof(AccountType.AzureServicePrincipal), nameof(AccountType.AzureOidc) };

    /// <summary>
    /// The Azure CLI's own override of <c>az cloud set</c>. Squid's Azure accounts name no cloud and each run gives az a
    /// fresh AZURE_CONFIG_DIR, so this variable in the server's environment is the only thing that ever made the Azure CLI
    /// path sign in anywhere but the global cloud; the native path honours it the same way.
    /// </summary>
    public const string AzureCloudNameVariable = "AZURE_CLOUD_NAME";

    public static string FindBundled() => File.Exists(BundledPath) ? BundledPath : null;

    /// <summary>The plugin path for this method and AWS region, or null to use the AWS CLI.</summary>
    public static string ForAws(string authMethod, string awsRegion, string pluginPath) => pluginPath != null && NativeAwsMethods.Contains(authMethod ?? string.Empty) && AwsEndpoints.IsSupported(awsRegion) ? pluginPath : null;

    /// <summary>
    /// The plugin path for an AKS target, or null to use the Azure CLI: for admin credentials (a local account's client
    /// certificate) and for a cloud squid-calamari does not sign in to. Whether the cluster signs in with Entra ID is only
    /// known once its kubeconfig is fetched; squid-calamari answers that, and a local-accounts cluster keeps the Azure CLI.
    /// </summary>
    public static string ForAzure(string authMethod, string azureCloudName, bool useAdminCredentials, string pluginPath) => pluginPath != null && NativeAzureMethods.Contains(authMethod ?? string.Empty) && !useAdminCredentials && AzureClouds.Find(azureCloudName) != null ? pluginPath : null;

    /// <summary>The cloud the Azure CLI on this server signs in to: <see cref="AzureCloudNameVariable"/> when set, else AzureCloud.</summary>
    public static string AzureCloudName(Func<string, string> environment) => environment(AzureCloudNameVariable) is { Length: > 0 } name ? name : AzureClouds.Public.Name;
}
