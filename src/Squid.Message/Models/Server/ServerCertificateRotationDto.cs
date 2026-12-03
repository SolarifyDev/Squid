namespace Squid.Message.Models.Server;

/// <summary>Where one agent stands in a server-certificate rotation.</summary>
public enum ServerCertificateRotationState
{
    /// <summary>No capabilities probe has succeeded yet, so nothing is known about what the agent trusts.</summary>
    NotProbed = 0,

    /// <summary>The agent predates certificate rotation: it keeps trusting only the certificate it already trusts, so promoting the next certificate would strand it until it is upgraded.</summary>
    Unsupported = 1,

    /// <summary>The agent can be told but has not yet taken in what the server vouches for (or still trusts a retired certificate).</summary>
    Pending = 2,

    /// <summary>The agent trusts the server's current and next certificates and no retired one.</summary>
    Confirmed = 3
}

/// <summary>The state of a server-certificate rotation: what the server presents, what it is rotating to, and which agents have confirmed it.</summary>
public class ServerCertificateRotationDto
{
    public string CurrentThumbprint { get; set; }

    /// <summary>Null when no rotation is in progress.</summary>
    public string NextThumbprint { get; set; }

    public List<string> RetiredThumbprints { get; set; } = new();

    /// <summary>True when every enabled agent has confirmed the next certificate: only then is promoting it safe for all of them.</summary>
    public bool ReadyToPromote { get; set; }

    public int ConfirmedCount { get; set; }

    public int PendingCount { get; set; }

    public int UnsupportedCount { get; set; }

    public int NotProbedCount { get; set; }

    public List<ServerCertificateRotationMachineDto> Machines { get; set; } = new();
}

public class ServerCertificateRotationMachineDto
{
    public int MachineId { get; set; }

    public string Name { get; set; }

    public int SpaceId { get; set; }

    public string CommunicationStyle { get; set; }

    public bool IsDisabled { get; set; }

    public string AgentVersion { get; set; }

    public ServerCertificateRotationState State { get; set; }
}
