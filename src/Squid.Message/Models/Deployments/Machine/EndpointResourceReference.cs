using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Models.Deployments.Machine;

public class EndpointResourceReference
{
    public EndpointResourceType Type { get; set; }

    public int ResourceId { get; set; }

    /// <summary>The referenced account, when this reference names one; it must be in the message's space.</summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.DeploymentAccount)]
    public int? AccountId => Type == EndpointResourceType.AuthenticationAccount ? ResourceId : null;

    /// <summary>The referenced certificate, when this reference names one; it must be in the message's space.</summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.Certificate)]
    public int? CertificateId => Type is EndpointResourceType.ClientCertificate or EndpointResourceType.ClusterCertificate ? ResourceId : null;
}
