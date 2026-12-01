using Squid.CloudAuth.Aws;
using Squid.CloudAuth.Azure;
using Squid.CloudAuth.Google;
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

    /// <summary>
    /// gcloud's own settings, read from the server's environment, that change where, as whom or through what gcloud reaches
    /// Google: endpoint overrides, another universe, impersonation, a ready-made access token, gcloud's proxy and CA bundle.
    /// Each GKE run gives gcloud a fresh CLOUDSDK_CONFIG, so these variables are the only gcloud configuration that ever
    /// reached the gcloud path; with any of them set, GKE targets keep gcloud, which honours them.
    /// </summary>
    public static readonly IReadOnlyList<string> GcloudConnectionVariables = new[] { "CLOUDSDK_API_ENDPOINT_OVERRIDES_CONTAINER", "CLOUDSDK_AUTH_TOKEN_HOST", "CLOUDSDK_CORE_UNIVERSE_DOMAIN", "CLOUDSDK_AUTH_IMPERSONATE_SERVICE_ACCOUNT", "CLOUDSDK_AUTH_ACCESS_TOKEN_FILE", "CLOUDSDK_PROXY_TYPE", "CLOUDSDK_PROXY_ADDRESS", "CLOUDSDK_PROXY_PORT", "CLOUDSDK_CORE_CUSTOM_CA_CERTS_FILE" };

    public static string FindBundled() => File.Exists(BundledPath) ? BundledPath : null;

    /// <summary>The plugin path for this method and AWS region, or null to use the AWS CLI.</summary>
    public static string ForAws(string authMethod, string awsRegion, string pluginPath) => pluginPath != null && NativeAwsMethods.Contains(authMethod ?? string.Empty) && AwsEndpoints.IsSupported(awsRegion) ? pluginPath : null;

    /// <summary>
    /// The plugin path for an AKS target, or null to use the Azure CLI: for admin credentials (a local account's client
    /// certificate) and for a cloud squid-calamari does not sign in to. Whether the cluster signs in with Entra ID is only
    /// known once its kubeconfig is fetched; squid-calamari answers that, and a local-accounts cluster keeps the Azure CLI.
    /// </summary>
    public static string ForAzure(string authMethod, string azureCloudName, bool useAdminCredentials, string pluginPath) => pluginPath != null && NativeAzureMethods.Contains(authMethod ?? string.Empty) && !useAdminCredentials && AzureClouds.Find(azureCloudName) != null ? pluginPath : null;

    /// <summary>
    /// The plugin path for a GKE target, or null to use gcloud: only for a Google Cloud account whose JSON key is a service
    /// account key of Google's own cloud (workload identity federation, user credentials, another universe or a token
    /// endpoint outside Google keep gcloud), on a server that does not tune gcloud's connection.
    /// </summary>
    public static string ForGoogle(string authMethod, string jsonKey, bool gcloudConnectionConfigured, string pluginPath) => pluginPath != null && authMethod == nameof(AccountType.GoogleCloudAccount) && !gcloudConnectionConfigured && GoogleServiceAccountKey.Read(jsonKey)?.IsGoogleServiceAccount == true ? pluginPath : null;

    /// <summary>Whether the server's environment sets any of <see cref="GcloudConnectionVariables"/>.</summary>
    public static bool GcloudConnectionConfigured(Func<string, string> environment) => GcloudConnectionVariables.Any(name => !string.IsNullOrEmpty(environment(name)));

    /// <summary>The cloud the Azure CLI on this server signs in to: <see cref="AzureCloudNameVariable"/> when set, else AzureCloud.</summary>
    public static string AzureCloudName(Func<string, string> environment) => environment(AzureCloudNameVariable) is { Length: > 0 } name ? name : AzureClouds.Public.Name;
}
