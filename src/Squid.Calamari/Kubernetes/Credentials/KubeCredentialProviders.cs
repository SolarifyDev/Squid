using Squid.Calamari.Kubernetes.Credentials.Providers.AwsEks;
using Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;
using Squid.Calamari.Kubernetes.Credentials.Providers.GcpGke;

namespace Squid.Calamari.Kubernetes.Credentials;

/// <summary>The clouds squid-calamari signs Kubernetes credentials for. A new cloud is a folder under Providers/ plus its line here.</summary>
public static class KubeCredentialProviders
{
    private static readonly Lazy<HttpClient> SharedHttp = new(() => new HttpClient { Timeout = TimeSpan.FromSeconds(30) });

    public static IEnumerable<IKubeCredentialProvider> Credentials(HttpClient http = null, TimeProvider clock = null)
    {
        yield return new AwsEksCredentialProvider(http ?? SharedHttp.Value, clock ?? TimeProvider.System);
        yield return new AzureAksCredentialProvider(http ?? SharedHttp.Value, clock ?? TimeProvider.System);
        yield return new GcpGkeCredentialProvider(http ?? SharedHttp.Value, clock ?? TimeProvider.System);
    }

    public static IEnumerable<IKubeCredentialDiagnostics> Diagnostics(HttpClient http = null, TimeProvider clock = null)
    {
        yield return new AwsEksDiagnostics(http ?? SharedHttp.Value, clock ?? TimeProvider.System);
    }

    public static IEnumerable<IKubeClusterProvider> Clusters(HttpClient http = null, TimeProvider clock = null)
    {
        yield return new AksClusterProvider(http ?? SharedHttp.Value, clock ?? TimeProvider.System);
        yield return new GkeClusterProvider(http ?? SharedHttp.Value, clock ?? TimeProvider.System);
    }
}
