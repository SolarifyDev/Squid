using System.Text.Json;
using Serilog;

namespace Squid.Tentacle.Certificate;

/// <summary>
/// Persists what an agent has LEARNED from its server: the announced thumbprints, so a restart keeps trusting the
/// certificate the server is about to switch to, and the retired thumbprints, so a restart does not trust a retired
/// certificate again. The configured thumbprint (what registration returns) is never stored here: this file only ever
/// ADDS trust the server announced, or REMOVES trust the server retired, over an already-trusted channel.
///
/// <para>Reads never throw: a missing, unreadable or corrupt file is an empty state (the agent then trusts exactly what it
/// did before rotation existed). Writes are atomic (temp file + move) so a crash cannot leave a half-written file.</para>
/// </summary>
public sealed class ServerTrustStore
{
    public const string FileName = "server-trust.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _path;

    public ServerTrustStore(string certsPath)
    {
        _path = string.IsNullOrWhiteSpace(certsPath) ? null : Path.Combine(certsPath, FileName);
    }

    public bool IsPersistent => _path != null;

    /// <summary>The flattened announced thumbprints (retired ones are not subtracted here; see <see cref="ServerTrustSet"/>).</summary>
    public IReadOnlyList<string> Load() => LoadState().Announced;

    public ServerTrustState LoadState()
    {
        if (_path == null || !File.Exists(_path)) return new ServerTrustState();

        try
        {
            return ToState(JsonSerializer.Deserialize<StoredTrust>(File.ReadAllText(_path), JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning(ex, "Server trust file {Path} could not be read; ignoring it and trusting only the configured server thumbprint(s)", _path);

            return new ServerTrustState();
        }
    }

    public void Save(IReadOnlyCollection<string> announced)
        => Save(new ServerTrustState { AnnouncedBy = new Dictionary<string, List<string>> { [ServerTrustState.LegacyKey] = announced.ToList() } });

    public void Save(ServerTrustState state)
    {
        if (_path == null) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

            var temp = _path + ".tmp";

            File.WriteAllText(temp, JsonSerializer.Serialize(ToStored(state), JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not persist the announced server thumbprints to {Path}; they apply until the agent restarts", _path);
        }
    }

    /// <summary>
    /// Forgets everything learned from a previous server when registration now names a server that shares no thumbprint with
    /// it (<c>register --force</c> against a different server): the old server's announced and retired thumbprints say
    /// nothing about the new one. Registering again with the same server (any thumbprint it announced) keeps the file.
    /// </summary>
    public void ClearIfServerChanged(IEnumerable<string> registeredThumbprints)
    {
        if (_path == null || !File.Exists(_path)) return;

        var registered = ServerThumbprintFormat.Normalize(registeredThumbprints);
        var state = LoadState();
        var known = state.Announced.Concat(state.Retired);

        if (registered.Count == 0 || state.AnnouncedBy.Count == 0 || registered.Intersect(known, StringComparer.OrdinalIgnoreCase).Any()) return;

        TryDelete();
    }

    private void TryDelete()
    {
        try
        {
            File.Delete(_path);

            Log.Information("Registration named a different server; discarded the server thumbprints learned from the previous one ({Path})", _path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not delete the stale server trust file {Path}", _path);
        }
    }

    private static ServerTrustState ToState(StoredTrust stored)
    {
        var state = new ServerTrustState { Retired = ServerThumbprintFormat.Normalize(stored?.Retired).Take(ServerTrustState.MaxRetired).ToList() };

        foreach (var (key, list) in stored?.AnnouncedBy ?? new Dictionary<string, List<string>>())
        {
            var normalized = ServerThumbprintFormat.NormalizeAll(list);

            if (normalized.Count > 0) state.AnnouncedBy[NormalizeKey(key)] = normalized.ToList();
        }

        var legacy = ServerThumbprintFormat.NormalizeAll(stored?.Announced);

        if (state.AnnouncedBy.Count == 0 && legacy.Count > 0) state.AnnouncedBy[ServerTrustState.LegacyKey] = legacy.ToList();

        return state;
    }

    private static string NormalizeKey(string key) => ServerThumbprintFormat.IsValid(key) ? key.Trim().ToUpperInvariant() : ServerTrustState.LegacyKey;

    // "announced" stays the flat union so an older agent build reading this file after a downgrade sees what it always saw.
    private static StoredTrust ToStored(ServerTrustState state) => new() { Announced = state.Announced.ToList(), AnnouncedBy = state.AnnouncedBy, Retired = state.Retired };

    private sealed class StoredTrust
    {
        public List<string> Announced { get; set; } = new();

        public Dictionary<string, List<string>> AnnouncedBy { get; set; }

        public List<string> Retired { get; set; }
    }
}
