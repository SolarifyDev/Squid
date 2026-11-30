using Squid.CloudAuth.Aws;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.AwsEks;

/// <summary>
/// The endpoint of an AWS service for a region, honouring the AWS SDK / CLI v2 endpoint variables the same way
/// <c>aws eks get-token</c> does (https://docs.aws.amazon.com/sdkref/latest/guide/feature-ss-endpoints.html):
/// <c>AWS_ENDPOINT_URL_&lt;SERVICE&gt;</c>, then <c>AWS_ENDPOINT_URL</c>, else the partition's regional endpoint. A server
/// that reaches AWS through a VPC endpoint or FIPS host keeps working when the AWS CLI is replaced.
/// </summary>
public static class AwsServiceEndpoint
{
    public const string GlobalOverrideVariable = "AWS_ENDPOINT_URL";

    public static Uri Resolve(string service, string region, KubeCredentialRequest request)
    {
        var configured = request.Env($"{GlobalOverrideVariable}_{service.ToUpperInvariant()}") ?? request.Env(GlobalOverrideVariable);

        return configured == null ? AwsEndpoints.ServiceUri(service, region) : new Uri(configured.EndsWith('/') ? configured : configured + "/");
    }

    public static AwsStsClient Sts(HttpClient http, string region, KubeCredentialRequest request, TimeProvider clock) => new(http, Resolve("sts", region, request), region, clock);
}
