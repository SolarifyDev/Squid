using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Models.Deployments.Machine;

public class SshEndpointDto
{
    /// <summary>KDF scope used when encrypting/decrypting <see cref="ProxyPassword"/> at rest; bound with <c>endpoint.secret</c> purpose in V3 AAD.</summary>
    public const int ProxyPasswordKdfScope = 0;

    public string CommunicationStyle { get; set; }
    public string Host { get; set; }
    public int Port { get; set; } = 22;
    /// <summary>The fingerprint the operator configured. Strict: a host presenting another key is refused.</summary>
    public string Fingerprint { get; set; }

    /// <summary>The key Squid saw on the first connection while <see cref="Fingerprint"/> was empty. Advisory: a later change is reported but the connection continues. Never edited by the UI; reset when the operator edits <see cref="Fingerprint"/>.</summary>
    public string LearnedFingerprint { get; set; }
    public string RemoteWorkingDirectory { get; set; }
    public SshProxyType ProxyType { get; set; }
    public string ProxyHost { get; set; }
    public int ProxyPort { get; set; }
    public string ProxyUsername { get; set; }
    [SecretField(BoundTo = [nameof(ProxyType), nameof(ProxyHost), nameof(ProxyPort)])] public string ProxyPassword { get; set; }
    public List<EndpointResourceReference> ResourceReferences { get; set; }
}
