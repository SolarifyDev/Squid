using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Message.Contracts;

/// <summary>The connection settings of a Kubernetes API target, shared by registering one and testing a draft of one.</summary>
public interface IKubernetesApiConnectionSettings
{
    string ClusterUrl { get; }
    string Namespace { get; }
    bool SkipTlsVerification { get; }
    bool UsePodServiceAccount { get; }
    KubernetesApiEndpointProviderType ProviderType { get; }
    string ProviderConfig { get; }
    KubernetesApiEndpointProxyConfig Proxy { get; }
    List<EndpointResourceReference> ResourceReferences { get; }
}
