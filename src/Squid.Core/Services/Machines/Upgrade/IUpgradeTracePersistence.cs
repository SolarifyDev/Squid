using System.Text.Json;
using System.Text.Json.Serialization;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Machines.Upgrade;

/// <summary>
/// DB-backed durable persistence for an <see cref="UpgradeTraceSnapshot"/>.
/// Whichever server probes a machine writes what the agent reports of its latest
/// upgrade through to the <c>machine.last_upgrade_trace_json</c> column, and every
/// server answers from there: a probe fills only the in-memory
/// <see cref="IUpgradeEventTimelineStore"/> of the server that made it. The
/// <see cref="UpgradeTraceHydrator"/> re-populates that store at server startup.
///
/// <para><b>Cost</b>: written only when what the agent reports has changed
/// (<see cref="IUpgradeTracePersistenceGate"/>), so at most once per progress
/// poll while an upgrade runs, and not at all by the probes of a machine whose
/// upgrade is over.</para>
///
/// <para><b>Stability</b>: this interface is internal to the upgrade subsystem.
/// Tests use a fake implementation. Production wires
/// <see cref="UpgradeTracePersistence"/> via <see cref="IScopedDependency"/>.</para>
/// </summary>
public interface IUpgradeTracePersistence
{
    /// <summary>
    /// Persist <paramref name="snapshot"/> for <paramref name="machineId"/> to
    /// <c>machine.last_upgrade_trace_json</c> + set
    /// <c>last_upgrade_trace_updated_at</c>. Atomic single-row update via
    /// <see cref="IRepository.ExecuteUpdateAsync{T}"/> — no entity tracking, no
    /// concurrent-write race with concurrent <c>UpdateMachineAsync</c> calls.
    /// </summary>
    Task SaveAsync(int machineId, UpgradeTraceSnapshot snapshot, CancellationToken ct);

    /// <summary>
    /// What <paramref name="machineId"/> last reported of its latest upgrade, whichever server heard it. Null when it reported none, or
    /// nothing since the one saved at <paramref name="known"/>: asking again costs no more than looking at the row.
    /// </summary>
    Task<SavedUpgradeTrace> LoadAsync(int machineId, DateTimeOffset? known, CancellationToken ct);

    /// <summary>
    /// Load every machine row with a non-NULL <c>last_upgrade_trace_json</c> for
    /// the hydrator. Skips rows where deserialisation fails (logged warning) so
    /// one corrupt JSON blob can't block startup.
    /// </summary>
    Task<IReadOnlyList<(int MachineId, UpgradeTraceSnapshot Snapshot)>> LoadAllAsync(CancellationToken ct);
}

/// <summary>A trace and when it was saved, which tells it apart from the one before.</summary>
public sealed record SavedUpgradeTrace(UpgradeTraceSnapshot Snapshot, DateTimeOffset? SavedAt);

public sealed class UpgradeTracePersistence : IUpgradeTracePersistence, IScopedDependency
{
    /// <summary>
    /// Stable JSON serialisation contract. The wrapper keys are written via
    /// explicit <c>[JsonPropertyName]</c> on <see cref="UpgradeTraceSnapshot"/>
    /// and the nested <see cref="UpgradeStatusPayload"/> / <see cref="UpgradeEvent"/>;
    /// camelCase is set anyway to match the existing persistence convention and
    /// guard against a future plain-POCO field slipping in without an attribute.
    /// Pinned by <c>UpgradeTracePersistenceShapeTests</c> so a future
    /// <see cref="JsonSerializerOptions"/> default change doesn't silently break
    /// the hydration round-trip on operators' existing rows.
    /// </summary>
    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        Converters = { new TextWithoutNulls() },
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly IRepository _repository;

    // Parallel health checks persist terminal upgrade traces through this scope's shared DbContext, so the write goes through the gate.
    private readonly IScopedDbGate _dbGate;

    public UpgradeTracePersistence(IRepository repository, IScopedDbGate dbGate = null)
    {
        _repository = repository;
        _dbGate = dbGate ?? new ScopedDbGate();
    }

    public async Task SaveAsync(int machineId, UpgradeTraceSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var json = JsonSerializer.Serialize(snapshot, SerializerOptions);

        var now = DateTimeOffset.UtcNow;

        await _dbGate.RunAsync(() => _repository.ExecuteUpdateAsync<Machine>(
            m => m.Id == machineId,
            s => s.SetProperty(m => m.LastUpgradeTraceJson, json)
                  .SetProperty(m => m.LastUpgradeTraceUpdatedAt, (DateTimeOffset?)now),
            ct), ct).ConfigureAwait(false);
    }

    public async Task<SavedUpgradeTrace> LoadAsync(int machineId, DateTimeOffset? known, CancellationToken ct)
    {
        var row = await _dbGate.RunAsync(() => _repository.QueryNoTracking<Machine>(m => m.Id == machineId && m.LastUpgradeTraceJson != null && (known == null || m.LastUpgradeTraceUpdatedAt != known))
            .Select(m => new { m.LastUpgradeTraceJson, m.LastUpgradeTraceUpdatedAt })
            .SingleOrDefaultAsync(ct), ct).ConfigureAwait(false);

        return row == null ? null : new SavedUpgradeTrace(TryDeserialize(machineId, row.LastUpgradeTraceJson) ?? new UpgradeTraceSnapshot(), row.LastUpgradeTraceUpdatedAt);
    }

    public async Task<IReadOnlyList<(int MachineId, UpgradeTraceSnapshot Snapshot)>> LoadAllAsync(CancellationToken ct)
    {
        // Project to (id, json) — avoid full entity hydration just for the trace
        // blob on startup. Skip rows with NULL json (machines that never had a
        // terminal upgrade observed).
        var rows = await _repository.QueryNoTracking<Machine>(m => m.LastUpgradeTraceJson != null)
            .Select(m => new { m.Id, m.LastUpgradeTraceJson })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var results = new List<(int, UpgradeTraceSnapshot)>(rows.Count);

        foreach (var row in rows)
        {
            var snapshot = TryDeserialize(row.Id, row.LastUpgradeTraceJson);

            if (snapshot != null) results.Add((row.Id, snapshot));
        }

        return results;
    }

    private static UpgradeTraceSnapshot TryDeserialize(int machineId, string json)
    {
        try
        {
            return JsonSerializer.Deserialize<UpgradeTraceSnapshot>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            // One corrupted row can't block startup. Log + skip so the next
            // terminal upgrade overwrites the bad blob without needing a
            // server-image rebuild.
            Log.Warning(ex,
                "Failed to deserialise persisted upgrade trace for machine {MachineId} — skipping. " +
                "The cache will repopulate from the next terminal upgrade for this machine.",
                machineId);

            return null;
        }
    }

    /// <summary>Postgres refuses this one character in a json value, and one of them in any text of a trace would keep the whole trace from being saved.</summary>
    private sealed class TextWithoutNulls : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value.Replace("\0", string.Empty));
    }
}
