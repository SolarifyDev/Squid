using Serilog;

namespace Squid.Tentacle.Certificate;

/// <summary>
/// The server thumbprints an agent trusts, as one set: the CONFIGURED ones (what registration / config named, as before
/// rotation existed) plus the ANNOUNCED ones (learned from the server over an already-trusted channel and persisted), minus
/// the RETIRED ones (also persisted, so a restart does not trust a retired certificate again just because the configuration
/// still names it). Announced thumbprints are kept per announcing server. Every consumer — the Halibut trust list, the polling pin, the registration TLS check and the capabilities
/// report — reads <see cref="Effective"/>, so they cannot disagree about who the agent trusts.
/// </summary>
public sealed class ServerTrustSet
{
    private readonly object _gate = new();
    private readonly ServerTrustStore _store;
    private IReadOnlyList<string> _configured = Array.Empty<string>();
    private ServerTrustState _state;
    private bool _canFollowRotation = true;

    public ServerTrustSet(ServerTrustStore store)
    {
        _store = store ?? new ServerTrustStore(null);
        _state = _store.LoadState();
    }

    /// <summary>
    /// Whether this agent can follow a server certificate switch. A polling agent that reaches its server through a proxy cannot
    /// probe which certificate is presented, so it stays on its configured pin and must not be reported as ready for a rotation:
    /// the capabilities report then leaves out the rotation service and the server shows it as unsupported (blocking promotion).
    /// </summary>
    public bool CanFollowRotation { get { lock (_gate) return _canFollowRotation; } set { lock (_gate) _canFollowRotation = value; } }

    public IReadOnlyList<string> Configured { get { lock (_gate) return _configured; } }

    public IReadOnlyList<string> Announced { get { lock (_gate) return _state.Announced; } }

    public IReadOnlyList<string> Retired { get { lock (_gate) return _state.Retired.ToList(); } }

    /// <summary>
    /// Configured first (so the first entry stays the primary pin), then announced ones not already present, without the retired
    /// ones. It never comes out empty when something was trusted: if retiring would leave nothing, the agent keeps what it had.
    /// </summary>
    public IReadOnlyList<string> Effective { get { lock (_gate) return ComputeEffective(); } }

    public void SetConfigured(IEnumerable<string> thumbprints)
    {
        lock (_gate)
        {
            _configured = Union(thumbprints ?? Array.Empty<string>(), Array.Empty<string>());

            LogRetiredStillNamed();
        }
    }

    /// <summary>
    /// Applies a server announcement: the server's current certificate and the ones it is rotating to become the announced
    /// set (persisted), and any retired thumbprint stops being trusted, durably. The current thumbprint is never retirable by the
    /// same announcement, so an announcement cannot leave the agent trusting nothing the server presents. Returns whether anything
    /// changed; an announcement without a valid current thumbprint changes nothing.
    /// </summary>
    public bool Apply(string current, IEnumerable<string> next, IEnumerable<string> retired)
    {
        var currentThumbprint = ServerThumbprintFormat.NormalizeAll(new[] { current }).FirstOrDefault();

        if (currentThumbprint == null) return false;

        var retiredNow = ServerThumbprintFormat.NormalizeAll(retired).Where(r => r != currentThumbprint).ToList();
        var announced = ServerThumbprintFormat.NormalizeAll(new[] { currentThumbprint }.Concat(next ?? Array.Empty<string>())).Where(a => !retiredNow.Contains(a)).ToList();

        lock (_gate)
        {
            var updated = BuildUpdatedState(currentThumbprint, announced, retiredNow);

            if (updated.SameAs(_state)) return false;

            _state = updated;
            _store.Save(_state);

            LogRetiredStillNamed();

            return true;
        }
    }

    // Caller holds _gate.
    private ServerTrustState BuildUpdatedState(string announcer, List<string> announced, List<string> retiredNow)
    {
        var updated = _state.Clone();

        updated.AnnouncedBy = KeepOtherServers(announcer);
        updated.AnnouncedBy[announcer] = announced;
        updated.Retired = updated.Retired.Where(r => !announced.Contains(r, StringComparer.OrdinalIgnoreCase)).Concat(retiredNow).Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(ServerTrustState.MaxRetired).ToList();

        return updated;
    }

    // Each announcing server owns its own entry, keyed by its current thumbprint, so two rotating servers never overwrite each other.
    // An entry that listed this server's current thumbprint as its NEXT one belongs to the same server before its promotion, and the
    // old pre-grouping list has no known owner: both are replaced by this announcement. Caller holds _gate.
    private Dictionary<string, List<string>> KeepOtherServers(string announcer)
        => _state.AnnouncedBy.Where(kv => kv.Key != ServerTrustState.LegacyKey && kv.Key != announcer && !kv.Value.Contains(announcer, StringComparer.OrdinalIgnoreCase)).ToDictionary(kv => kv.Key, kv => kv.Value.ToList());

    // Caller holds _gate.
    private List<string> ComputeEffective()
    {
        var candidates = Union(_configured, _state.Announced);
        var kept = candidates.Where(c => !_state.IsRetired(c)).ToList();

        return kept.Count > 0 ? kept : candidates;
    }

    // Caller holds _gate.
    private void LogRetiredStillNamed()
    {
        var candidates = Union(_configured, _state.Announced);
        var retired = candidates.Where(_state.IsRetired).ToList();

        if (retired.Count == 0) return;

        if (retired.Count == candidates.Count)
            Log.Warning("Every server thumbprint this agent knows ({Count}) was retired by the server; keeping them so the agent is not left trusting nothing. Re-register or update ServerCertificate", retired.Count);
        else
            Log.Information("{Count} configured server thumbprint(s) were retired by the server and are not trusted", retired.Count);
    }

    private static List<string> Union(IEnumerable<string> first, IEnumerable<string> second)
        => first.Concat(second).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
