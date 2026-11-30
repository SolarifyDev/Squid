using Squid.Message.Enums;

namespace Squid.Message.Models.Deployments.Machine;

public class KubernetesApiEndpointDto
{
    // Core
    public string CommunicationStyle { get; set; }
    public string ClusterUrl { get; set; }
    public string Namespace { get; set; }
    public string SkipTlsVerification { get; set; }
    public string ClusterCertificatePath { get; set; }

    // Authenticate with the service account of the pod Squid runs in (token + CA mounted at
    // /var/run/secrets/kubernetes.io/serviceaccount) instead of an account. Absent in older
    // endpoints, which therefore keep needing an account or client certificate.
    public bool UsePodServiceAccount { get; set; }

    // Provider-specific (type-discriminated)
    public KubernetesApiEndpointProviderType ProviderType { get; set; }
    public string ProviderConfig { get; set; }

    // Proxy (optional)
    public KubernetesApiEndpointProxyConfig Proxy { get; set; }

    // References
    public List<EndpointResourceReference> ResourceReferences { get; set; }
}
