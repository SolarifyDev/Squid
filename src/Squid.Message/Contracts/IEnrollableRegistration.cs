using Squid.Message.Enums;

namespace Squid.Message.Contracts;

/// <summary>
/// A registration an agent sends for itself that a target enrollment ticket can authorize: the registration of one <see cref="Style"/> of target,
/// with the values the ticket binds. Implemented explicitly, so none of it changes what the registration reads or writes on the wire.
/// </summary>
public interface IEnrollableRegistration
{
    CommunicationStyle Style { get; }

    int SpaceId { get; }

    string MachineName { get; }

    /// <summary>Comma-separated, as the agent sends them.</summary>
    string Roles { get; }

    /// <summary>Environment names, comma-separated, as the agent sends them.</summary>
    string Environments { get; }

    /// <summary>The id the agent polls under; null for a target the server connects to.</summary>
    string SubscriptionId { get; }

    int? MachinePolicyId { get; }

    /// <summary>The thumbprint of the agent's certificate.</summary>
    string Thumbprint { get; }

    /// <summary>The address the server connects to; null for an agent that polls.</summary>
    string Uri { get; }

    /// <summary>
    /// Whether the agent makes a new certificate when it starts again (a Kubernetes agent keeps its certificate in the pod, not on a volume),
    /// so registering again legitimately changes the thumbprint. An agent that keeps its certificate never does.
    /// </summary>
    bool RenewsCertificateOnStart { get; }
}
