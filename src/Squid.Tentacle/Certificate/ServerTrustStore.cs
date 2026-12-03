using System.Text.Json;
using Serilog;

namespace Squid.Tentacle.Certificate;

/// <summary>
/// Persists the server thumbprints an agent has LEARNED from its server (the announced set), so a restart keeps trusting
/// the certificate the server is about to switch to. The configured thumbprint (what registration returns) is never
/// stored here: this file only ever ADDS trust the server announced over an already-trusted channel.
///
/// <para>Reads never throw: a missing, unreadable or corrupt file is an empty set (the agent then trusts exactly what it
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

    public IReadOnlyList<string> Load()
    {
        if (_path == null || !File.Exists(_path)) return Array.Empty<string>();

        try
        {
            var state = JsonSerializer.Deserialize<StoredTrust>(File.ReadAllText(_path), JsonOptions);

            return ServerThumbprintFormat.NormalizeAll(state?.Announced);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning(ex, "Server trust file {Path} could not be read; ignoring it and trusting only the configured server thumbprint(s)", _path);

            return Array.Empty<string>();
        }
    }

    public void Save(IReadOnlyCollection<string> announced)
    {
        if (_path == null) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

            var temp = _path + ".tmp";

            File.WriteAllText(temp, JsonSerializer.Serialize(new StoredTrust { Announced = announced.ToList() }, JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not persist the announced server thumbprints to {Path}; they apply until the agent restarts", _path);
        }
    }

    private sealed class StoredTrust
    {
        public List<string> Announced { get; set; } = new();
    }
}
