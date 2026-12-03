namespace Squid.Tentacle.Certificate;

/// <summary>
/// The server thumbprints an agent trusts, as one set: the CONFIGURED ones (what registration / config named, as before
/// rotation existed) plus the ANNOUNCED ones (learned from the server over an already-trusted channel and persisted).
/// Every consumer — the Halibut trust list, the polling pin, the registration TLS check and the capabilities report —
/// reads <see cref="Effective"/>, so they cannot disagree about who the agent trusts.
/// </summary>
public sealed class ServerTrustSet
{
    private readonly object _gate = new();
    private readonly ServerTrustStore _store;
    private IReadOnlyList<string> _configured = Array.Empty<string>();
    private IReadOnlyList<string> _announced;
    private bool _canFollowRotation = true;

    public ServerTrustSet(ServerTrustStore store)
    {
        _store = store ?? new ServerTrustStore(null);
        _announced = _store.Load();
    }

    /// <summary>
    /// Whether this agent can follow a server certificate switch. A polling agent that reaches its server through a proxy cannot
    /// probe which certificate is presented, so it stays on its configured pin and must not be reported as ready for a rotation:
    /// the capabilities report then leaves out the rotation service and the server shows it as unsupported (blocking promotion).
    /// </summary>
    public bool CanFollowRotation { get { lock (_gate) return _canFollowRotation; } set { lock (_gate) _canFollowRotation = value; } }

    public IReadOnlyList<string> Configured { get { lock (_gate) return _configured; } }

    public IReadOnlyList<string> Announced { get { lock (_gate) return _announced; } }

    /// <summary>Configured first (so the first entry stays the primary pin), then announced ones not already present.</summary>
    public IReadOnlyList<string> Effective { get { lock (_gate) return Union(_configured, _announced); } }

    public void SetConfigured(IEnumerable<string> thumbprints)
    {
        lock (_gate)
            _configured = Union(thumbprints ?? Array.Empty<string>(), Array.Empty<string>());
    }

    /// <summary>
    /// Applies a server announcement: the server's current certificate and the ones it is rotating to become the announced
    /// set (persisted), and any retired thumbprint stops being trusted. The current thumbprint is never retirable by the same
    /// announcement, so an announcement cannot leave the agent trusting nothing the server presents. Returns whether anything changed;
    /// an announcement without a valid current thumbprint changes nothing.
    /// </summary>
    public bool Apply(string current, IEnumerable<string> next, IEnumerable<string> retired)
    {
        var currentThumbprint = ServerThumbprintFormat.NormalizeAll(new[] { current }).FirstOrDefault();

        if (currentThumbprint == null) return false;

        var retiredSet = ServerThumbprintFormat.NormalizeAll(retired).Where(r => r != currentThumbprint).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var announced = ServerThumbprintFormat.NormalizeAll(new[] { currentThumbprint }.Concat(next ?? Array.Empty<string>())).Where(a => !retiredSet.Contains(a)).ToList();

        lock (_gate)
        {
            var remaining = _configured.Where(c => !retiredSet.Contains(c)).ToList();
            var changed = !announced.SequenceEqual(_announced, StringComparer.OrdinalIgnoreCase) || remaining.Count != _configured.Count;

            _configured = remaining;
            _announced = announced;

            if (changed) _store.Save(announced);

            return changed;
        }
    }

    private static List<string> Union(IEnumerable<string> first, IEnumerable<string> second)
        => first.Concat(second).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
