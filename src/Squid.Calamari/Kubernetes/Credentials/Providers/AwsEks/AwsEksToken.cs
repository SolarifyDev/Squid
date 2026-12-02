using System.Text;
using Squid.CloudAuth.Aws;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.AwsEks;

/// <summary>
/// The token <c>aws eks get-token</c> writes, byte for byte: a GET of STS GetCallerIdentity presigned for 60 seconds and
/// for the header <c>x-k8s-aws-id: &lt;cluster name&gt;</c>, base64url-encoded without padding behind <c>k8s-aws-v1.</c>.
/// EKS replays the URL against STS to learn the caller's IAM identity, and the signed header binds it to one cluster.
/// Valid for 14 minutes, the expiry the AWS CLI reports.
/// </summary>
public static class AwsEksToken
{
    public const string Prefix = "k8s-aws-v1.";
    public const string ClusterIdHeader = "x-k8s-aws-id";
    public const int PresignedUrlExpiresSeconds = 60;

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(14);

    /// <param name="stsEndpoint">The STS endpoint the URL targets; the region's regional endpoint when null.</param>
    public static KubeCredential Create(AwsSigningCredentials credentials, string clusterName, string region, DateTimeOffset now, Uri stsEndpoint = null)
    {
        var url = PresignedUrl(credentials, clusterName, region, now, stsEndpoint ?? AwsEndpoints.ServiceUri("sts", region));

        return new KubeCredential(Prefix + Base64UrlWithoutPadding(url), now + Lifetime);
    }

    private static string PresignedUrl(AwsSigningCredentials credentials, string clusterName, string region, DateTimeOffset now, Uri stsEndpoint)
    {
        var getCallerIdentity = new Uri(stsEndpoint, "?Action=GetCallerIdentity&Version=2011-06-15");
        var signer = new AwsSigV4(credentials, region, "sts");

        return signer.Presign(getCallerIdentity, new Dictionary<string, string> { [ClusterIdHeader] = clusterName }, PresignedUrlExpiresSeconds, now);
    }

    internal static string Base64UrlWithoutPadding(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
