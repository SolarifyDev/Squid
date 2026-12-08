using Squid.Message.Attributes;

namespace Squid.Message.Models.Deployments.Machine;

public class KubernetesApiEndpointProxyConfig
{
    public string Host { get; set; }
    public string Port { get; set; }
    public string Username { get; set; }
    [SecretField(BoundTo = [nameof(Host), nameof(Port)])] public string Password { get; set; }
}
