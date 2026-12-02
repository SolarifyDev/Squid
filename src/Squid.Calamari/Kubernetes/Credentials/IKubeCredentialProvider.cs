namespace Squid.Calamari.Kubernetes.Credentials;

/// <summary>A cloud whose Kubernetes clusters squid-calamari authenticates to, selected by <see cref="Name"/> (e.g. <c>aws-eks</c>).</summary>
public interface IKubeProvider
{
    string Name { get; }
}

/// <summary>
/// Produces the bearer token kubectl sends to a cluster, the way a client-go exec credential plugin does (the role
/// <c>aws eks get-token</c>, <c>kubelogin</c> and <c>gke-gcloud-auth-plugin</c> play). Inputs come from the request: its
/// options are the non-secret settings (cluster, region, role ARNs), its environment carries the secrets.
/// </summary>
public interface IKubeCredentialProvider : IKubeProvider
{
    Task<KubeCredential> GetAsync(KubeCredentialRequest request, CancellationToken ct);
}

/// <summary>
/// Answers the questions the kubectl-context script asks a cloud when a cluster rejected its token (who am I, where is the
/// cluster). A provider that has nothing to answer does not implement it.
/// </summary>
public interface IKubeCredentialDiagnostics : IKubeProvider
{
    IReadOnlyCollection<string> Queries { get; }

    Task<string> QueryAsync(string query, KubeCredentialRequest request, CancellationToken ct);
}

public sealed record KubeCredential(string Token, DateTimeOffset ExpiresAt);
