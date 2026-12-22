namespace Squid.Core.Services.Machines.Upgrade;

/// <summary>
/// Saves what a machine reports of its latest upgrade (status + events + Phase B
/// log) where every server can read it, each time it changed: while the upgrade
/// runs, so that whoever follows it sees it from any server, and its outcome.
///
/// <para>This is the single home for the "should we durably persist this trace,
/// and if so do it" decision, keeping that concern out of the health-check
/// strategy (whose job is probing the agent, not trace durability). It composes
/// three collaborators: the in-memory <see cref="IUpgradeEventTimelineStore"/>
/// (source of the current snapshot), the <see cref="IUpgradeTracePersistence"/>
/// (the DB write), and the <see cref="IUpgradeTracePersistenceGate"/> (dedup so
/// what the agent re-reports on every probe is written once, not per-probe).</para>
/// </summary>
public interface IUpgradeTracePersister
{
    /// <summary>
    /// Write the machine's current in-memory trace to the DB and mark the dedup
    /// gate. No-op when the machine reported none, or this one is already
    /// persisted. Never throws — a DB failure is logged and the gate left open to
    /// retry on the next probe.
    /// </summary>
    Task PersistIfChangedAsync(int machineId, CancellationToken ct);
}

public sealed class UpgradeTracePersister : IUpgradeTracePersister, IScopedDependency
{
    private readonly IUpgradeEventTimelineStore _store;
    private readonly IUpgradeTracePersistence _persistence;
    private readonly IUpgradeTracePersistenceGate _gate;

    public UpgradeTracePersister(IUpgradeEventTimelineStore store, IUpgradeTracePersistence persistence, IUpgradeTracePersistenceGate gate)
    {
        _store = store;
        _persistence = persistence;
        _gate = gate;
    }

    public async Task PersistIfChangedAsync(int machineId, CancellationToken ct)
    {
        var snapshot = new UpgradeTraceSnapshot { Status = _store.GetStatus(machineId), Events = _store.Get(machineId), Log = WithoutNulls(_store.GetLog(machineId)) };

        if (snapshot.IsEmpty) return;

        var signature = snapshot.Signature;

        if (_gate.AlreadyPersisted(machineId, signature)) return;

        try
        {
            await _persistence.SaveAsync(machineId, snapshot, ct).ConfigureAwait(false);

            _gate.MarkPersisted(machineId, signature);

            if (UpgradeStatusClassifier.IsTerminal(snapshot.Status?.Status)) Log.Information("[UpgradeAudit] Persisted terminal upgrade trace for machine {MachineId} (status {Status}) — survives server pod restart.", machineId, snapshot.Status.Status);
        }
        catch (Exception ex)
        {
            // Best-effort: a DB hiccup must not fail the health check. The
            // in-memory store still holds the trace; the gate is left open so
            // the next probe retries the write.
            Log.Warning(ex, "[UpgradeAudit] Failed to persist the upgrade trace of machine {MachineId} — in-memory cache still holds it; next health-check probe will retry the DB write.", machineId);
        }
    }

    // Postgres refuses this one character in a json value, and one of them would keep the whole trace from being saved.
    private static string WithoutNulls(string log) => log.Replace("\0", string.Empty);
}
