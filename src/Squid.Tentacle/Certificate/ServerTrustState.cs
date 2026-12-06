namespace Squid.Tentacle.Certificate;

/// <summary>
/// What an agent has learned from its servers and persists: the announced thumbprints, grouped by the server that announced
/// them (keyed by that server's current thumbprint, so two rotating servers cannot overwrite each other), and the retired set
/// (so a restart never trusts a retired certificate again just because the configuration still names it).
/// </summary>
public sealed class ServerTrustState
{
    /// <summary>Key for a pre-grouping file, whose announced list has no known announcer.</summary>
    public const string LegacyKey = "";

    public const int MaxRetired = 64;

    public Dictionary<string, List<string>> AnnouncedBy { get; set; } = new();

    public List<string> Retired { get; set; } = new();

    public IReadOnlyList<string> Announced => AnnouncedBy.Values.SelectMany(v => v).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public ServerTrustState Clone() => new()
    {
        AnnouncedBy = AnnouncedBy.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
        Retired = Retired.ToList()
    };

    public bool SameAs(ServerTrustState other)
    {
        if (AnnouncedBy.Count != other.AnnouncedBy.Count) return false;

        foreach (var (key, list) in AnnouncedBy)
            if (!other.AnnouncedBy.TryGetValue(key, out var otherList) || !list.SequenceEqual(otherList, StringComparer.OrdinalIgnoreCase)) return false;

        return Retired.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(other.Retired);
    }

    public bool IsRetired(string thumbprint) => Retired.Contains(thumbprint?.Trim(), StringComparer.OrdinalIgnoreCase);
}
