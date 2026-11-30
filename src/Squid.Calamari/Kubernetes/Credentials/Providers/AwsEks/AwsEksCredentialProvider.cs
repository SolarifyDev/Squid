using Squid.CloudAuth.Aws;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.AwsEks;

/// <summary>
/// <c>aws-eks</c>: the EKS token, signed natively with the AWS identity the account (and role chain) resolves to, so the
/// Squid server needs no AWS CLI for EKS. A static access key signs offline, as <c>aws eks get-token</c> does; a role or
/// web identity is first exchanged with STS in the cluster's region.
/// </summary>
public sealed class AwsEksCredentialProvider(HttpClient http, TimeProvider clock) : IKubeCredentialProvider
{
    public const string ProviderName = "aws-eks";

    public string Name => ProviderName;

    public async Task<KubeCredential> GetAsync(KubeCredentialRequest request, CancellationToken ct)
    {
        var options = AwsEksOptions.Parse(request);
        var sts = AwsServiceEndpoint.Sts(http, options.Region, request, clock);

        var credentials = await AwsCredentialChain.ResolveAsync(request, options, sts, ct).ConfigureAwait(false);

        return AwsEksToken.Create(credentials, options.ClusterName, options.Region, clock.GetUtcNow(), sts.Endpoint);
    }
}
