using Squid.Message.Attributes;

namespace Squid.Message.Models.Deployments.Machine;

public class OpenClawEndpointDto
{
    public string CommunicationStyle { get; set; }
    public string BaseUrl { get; set; }
    [SecretField] public string InlineGatewayToken { get; set; }
    [SecretField] public string InlineHooksToken { get; set; }
    public List<EndpointResourceReference> ResourceReferences { get; set; }
}
