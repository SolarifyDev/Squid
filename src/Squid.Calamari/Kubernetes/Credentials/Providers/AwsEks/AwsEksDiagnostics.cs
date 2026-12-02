using System.Text.Json;
using Squid.CloudAuth.Aws;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.AwsEks;

/// <summary>
/// What the kubectl-context script asks AWS after an EKS cluster rejected the token, answered natively in place of
/// <c>aws sts get-caller-identity --query Arn</c> (<see cref="CallerArn"/>) and <c>aws eks describe-cluster --query
/// cluster.endpoint</c> (<see cref="ClusterEndpoint"/>), with the identity the token was signed with. A refusal is thrown
/// as <see cref="AwsServiceException"/>, whose message is the AWS CLI's (<c>An error occurred (Code) when calling the X
/// operation: ...</c>), so the script reaches the same verdict either way. <see cref="PartitionCallerArn"/> asks what
/// <see cref="CallerArn"/> asks of the partition's default STS (<c>aws sts get-caller-identity --region us-east-1</c>),
/// which tells a key AWS does not know apart from one whose account has not enabled the cluster's opt-in region.
/// </summary>
public sealed class AwsEksDiagnostics(HttpClient http, TimeProvider clock) : IKubeCredentialDiagnostics
{
    public const string CallerArn = "caller-arn";
    public const string ClusterEndpoint = "cluster-endpoint";
    public const string PartitionCallerArn = "partition-caller-arn";

    public string Name => AwsEksCredentialProvider.ProviderName;

    public IReadOnlyCollection<string> Queries { get; } = new[] { CallerArn, ClusterEndpoint, PartitionCallerArn };

    public async Task<string> QueryAsync(string query, KubeCredentialRequest request, CancellationToken ct)
    {
        if (!Queries.Contains(query))
            throw new KubeCredentialException($"Unknown query '{query}' for {Name}. Known queries: {string.Join(", ", Queries)}.");

        var options = AwsEksOptions.Parse(request);
        var sts = AwsServiceEndpoint.Sts(http, query == PartitionCallerArn ? AwsEndpoints.PartitionDefaultRegion(options.Region) : options.Region, request, clock);

        var credentials = await AwsCredentialChain.ResolveAsync(request, options, sts, ct).ConfigureAwait(false);

        try
        {
            return query == ClusterEndpoint ? await DescribeClusterEndpointAsync(credentials, options, AwsServiceEndpoint.Resolve("eks", options.Region, request), ct).ConfigureAwait(false) : (await sts.GetCallerIdentityAsync(credentials, ct).ConfigureAwait(false)).Arn;
        }
        catch (Exception unreachable) when (unreachable is HttpRequestException or TaskCanceledException)
        {
            throw new KubeCredentialException($"Could not connect to AWS: {unreachable.Message}");
        }
    }

    // EKS DescribeCluster (https://docs.aws.amazon.com/eks/latest/APIReference/API_DescribeCluster.html): GET /clusters/{name}.
    private async Task<string> DescribeClusterEndpointAsync(AwsSigningCredentials credentials, AwsEksOptions options, Uri eks, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(eks, $"clusters/{Uri.EscapeDataString(options.ClusterName)}"));

        new AwsSigV4(credentials, options.Region, "eks").Sign(request, string.Empty, contentType: null, clock.GetUtcNow());

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new AwsServiceException("DescribeCluster", EksErrorCode(response, json), EksErrorMessage(json));

        return JsonDocument.Parse(json).RootElement.GetProperty("cluster").GetProperty("endpoint").GetString();
    }

    // EKS names the error in the x-amzn-ErrorType header ("ResourceNotFoundException:http://internal.amazon.com/...").
    private static string EksErrorCode(HttpResponseMessage response, string json)
    {
        var header = response.Headers.TryGetValues("x-amzn-ErrorType", out var values) ? values.FirstOrDefault() : null;

        return header?.Split(':')[0] ?? JsonField(json, "__type") ?? JsonField(json, "code") ?? $"HTTP {(int)response.StatusCode}";
    }

    private static string EksErrorMessage(string json) => JsonField(json, "message") ?? JsonField(json, "Message") ?? json;

    private static string JsonField(string json, string name)
    {
        try
        {
            return JsonDocument.Parse(json).RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
