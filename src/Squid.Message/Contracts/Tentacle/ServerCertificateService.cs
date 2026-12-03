namespace Squid.Message.Contracts.Tentacle;

/// <summary>
/// How the server tells an agent which server certificates to trust while the server's certificate is being rotated. The agent
/// hosts it; only a server that has a next certificate configured ever calls it, and an agent that predates it simply does not
/// register it (the server sees that in <see cref="ServerCertificateCapabilities.V1"/> being absent and leaves the agent on the
/// certificate it already trusts). The call arrives over the channel the agent already trusts, so it can only ever ADD trust the
/// server is vouching for, never replace the trust of an agent that has not been told.
/// </summary>
public interface IServerCertificateService
{
    ServerCertificateAnnouncementResponse Announce(ServerCertificateAnnouncement announcement);
}

/// <summary>Agent-side async contract (the one registered with Halibut); mirrors <see cref="IServerCertificateService"/>.</summary>
public interface IServerCertificateServiceAsync
{
    Task<ServerCertificateAnnouncementResponse> AnnounceAsync(ServerCertificateAnnouncement announcement, CancellationToken ct);
}

/// <summary>Server-side async proxy (HalibutRuntime.CreateAsyncClient). Methods must NOT take a CancellationToken.</summary>
public interface IAsyncServerCertificateService
{
    Task<ServerCertificateAnnouncementResponse> AnnounceAsync(ServerCertificateAnnouncement announcement);
}

public class ServerCertificateAnnouncement
{
    /// <summary>The thumbprint of the certificate the server presents now.</summary>
    public string Current { get; set; } = string.Empty;

    /// <summary>Thumbprints of certificates the server will present after a promotion; the agent trusts them in addition to <see cref="Current"/>.</summary>
    public List<string> Next { get; set; } = new();

    /// <summary>Thumbprints the operator has retired: the agent stops trusting them (only ever honoured when <see cref="Current"/> stays trusted).</summary>
    public List<string> Retired { get; set; } = new();
}

public class ServerCertificateAnnouncementResponse
{
    /// <summary>Every server thumbprint the agent trusts after applying the announcement.</summary>
    public List<string> TrustedThumbprints { get; set; } = new();

    public bool Changed { get; set; }
}

/// <summary>
/// Single source of truth for the strings both sides use for server-certificate rotation. Renaming either breaks the handshake
/// between mixed-version agents and servers.
/// </summary>
public static class ServerCertificateCapabilities
{
    /// <summary>Listed in <c>CapabilitiesResponse.SupportedServices</c> by an agent that hosts <see cref="IServerCertificateService"/>.</summary>
    public const string V1 = "IServerCertificateService/v1";

    /// <summary>Capabilities metadata key: comma-separated thumbprints of every server certificate the agent trusts right now.</summary>
    public const string TrustMetadataKey = "serverTrust";
}
