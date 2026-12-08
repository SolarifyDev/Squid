using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.Server;

namespace Squid.Core.Halibut;

/// <summary>
/// The pure rules of a server-certificate rotation, shared by the announcer (what to tell an agent) and the status report (what an
/// operator sees): one place decides what an agent must trust, so the two can never disagree.
/// </summary>
public static class ServerCertificateRotationPolicy
{
    public static bool RotationConfigured(IServerCertificateIdentity identity) => identity.Next != null || identity.Retired.Count > 0;

    public static bool AdvertisesService(CapabilitiesResponse response)
        => response?.SupportedServices != null && response.SupportedServices.Any(s => string.Equals(s, ServerCertificateCapabilities.V1, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<string> ReportedTrust(CapabilitiesResponse response)
    {
        if (response?.Metadata == null || !response.Metadata.TryGetValue(ServerCertificateCapabilities.TrustMetadataKey, out var raw)) return Array.Empty<string>();

        return SplitThumbprints(raw);
    }

    public static IReadOnlyList<string> SplitThumbprints(string raw)
        => (raw ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(t => t.ToUpperInvariant()).ToList();

    public static ServerCertificateAnnouncement BuildAnnouncement(IServerCertificateIdentity identity) => new()
    {
        Current = identity.Current,
        Next = identity.Next == null ? new List<string>() : new List<string> { identity.Next },
        Retired = identity.Retired.ToList()
    };

    /// <summary>
    /// True only while a rotation is configured, for an agent that can be told, and when it lacks something the server vouches for
    /// or still trusts a retired certificate. With no rotation configured it is always false, so an install that never rotates
    /// sends nothing.
    /// </summary>
    public static bool NeedsAnnouncement(IServerCertificateIdentity identity, bool agentAdvertisesService, IReadOnlyList<string> reported)
    {
        if (!agentAdvertisesService || !RotationConfigured(identity) || string.IsNullOrEmpty(identity.Current)) return false;

        return LacksWhatServerVouchesFor(identity, reported) || reported.Intersect(identity.Retired, StringComparer.OrdinalIgnoreCase).Any();
    }

    public static ServerCertificateRotationState Classify(IServerCertificateIdentity identity, MachineRuntimeCapabilities capabilities)
    {
        if (capabilities == null || capabilities.ObservedAt == null) return ServerCertificateRotationState.NotProbed;

        if (!capabilities.SupportsServerCertificateService) return ServerCertificateRotationState.Unsupported;

        var reported = capabilities.TrustedServerThumbprints;
        var stale = reported.Intersect(identity.Retired, StringComparer.OrdinalIgnoreCase).Any();

        return !LacksWhatServerVouchesFor(identity, reported) && !stale ? ServerCertificateRotationState.Confirmed : ServerCertificateRotationState.Pending;
    }

    private static bool LacksWhatServerVouchesFor(IServerCertificateIdentity identity, IReadOnlyList<string> reported)
    {
        var wanted = new List<string> { identity.Current };

        if (identity.Next != null) wanted.Add(identity.Next);

        return wanted.Any(w => !reported.Contains(w, StringComparer.OrdinalIgnoreCase));
    }
}
