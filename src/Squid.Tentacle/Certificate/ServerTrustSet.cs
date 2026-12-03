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

    public ServerTrustSet(ServerTrustStore store)
    {
        _store = store ?? new ServerTrustStore(null);
        _announced = _store.Load();
    }

    public IReadOnlyList<string> Configured { get { lock (_gate) return _configured; } }

    public IReadOnlyList<string> Announced { get { lock (_gate) return _announced; } }

    /// <summary>Configured first (so the first entry stays the primary pin), then announced ones not already present.</summary>
    public IReadOnlyList<string> Effective { get { lock (_gate) return Union(_configured, _announced); } }

    public void SetConfigured(IEnumerable<string> thumbprints)
    {
        lock (_gate)
            _configured = Union(thumbprints ?? Array.Empty<string>(), Array.Empty<string>());
    }

    /// <summary>Replaces the announced set wholesale and persists it; returns whether it changed.</summary>
    public bool ReplaceAnnounced(IEnumerable<string> thumbprints)
    {
        var replacement = ServerThumbprintFormat.NormalizeAll(thumbprints);

        lock (_gate)
        {
            if (replacement.SequenceEqual(_announced, StringComparer.OrdinalIgnoreCase)) return false;

            _announced = replacement;
            _store.Save(replacement);

            return true;
        }
    }

    /// <summary>Makes <paramref name="thumbprint"/> the only configured one, retiring the old: only called once the agent has talked to the server using that thumbprint.</summary>
    public void PromoteConfigured(string thumbprint)
    {
        lock (_gate)
            _configured = new[] { thumbprint.Trim() };
    }

    private static List<string> Union(IEnumerable<string> first, IEnumerable<string> second)
        => first.Concat(second).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
