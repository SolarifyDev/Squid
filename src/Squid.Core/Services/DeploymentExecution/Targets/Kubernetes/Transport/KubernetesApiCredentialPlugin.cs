using Squid.CloudAuth.Aws;
using Squid.Message.Enums;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>
/// When the kubectl-context script makes squid-calamari kubectl's credential plugin (<c>squid-calamari kube-credential</c>)
/// instead of the cloud's CLI. Only when the server ships squid-calamari (the API image has it at <see cref="BundledPath"/>)
/// and it can sign for the authentication method and region; everywhere else the script keeps using the cloud CLI exactly
/// as before.
/// </summary>
public static class KubernetesApiCredentialPlugin
{
    /// <summary>Where Dockerfile.Api puts the self-contained squid-calamari (<c>COPY --from=build /calamari/ /squid/bin/</c>).</summary>
    public const string BundledPath = "/squid/bin/squid-calamari";

    // The EC2 instance role stays on the AWS CLI: its credentials come from the CLI's default chain (instance metadata,
    // container credentials, IRSA, profiles), which squid-calamari does not reimplement.
    private static readonly HashSet<string> NativeAwsMethods = new(StringComparer.Ordinal) { nameof(AccountType.AmazonWebServicesAccount), nameof(AccountType.AmazonWebServicesRoleAccount), nameof(AccountType.AmazonWebServicesOidcAccount) };

    public static string FindBundled() => File.Exists(BundledPath) ? BundledPath : null;

    /// <summary>The plugin path for this method and AWS region, or null to use the AWS CLI.</summary>
    public static string ForAws(string authMethod, string awsRegion, string pluginPath) => pluginPath != null && NativeAwsMethods.Contains(authMethod ?? string.Empty) && AwsEndpoints.IsSupported(awsRegion) ? pluginPath : null;
}
