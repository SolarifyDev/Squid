using System.Linq;
using Squid.Core.Services.Machines.Upgrade;

namespace Squid.UnitTests.Services.Machines.Upgrade;

/// <summary>The rows every server reads and writes, in memory: each save is told apart from the one before, as in the database.</summary>
internal sealed class FakeUpgradeTraces : IUpgradeTracePersistence
{
    private readonly Dictionary<int, SavedUpgradeTrace> _rows = [];
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

    /// <summary>For each read, whether it had to bring the trace.</summary>
    public List<bool> Reads { get; } = [];

    public Exception Failure { get; set; }

    public Task SaveAsync(int machineId, UpgradeTraceSnapshot snapshot, CancellationToken ct)
    {
        if (Failure != null) throw Failure;

        _rows[machineId] = new SavedUpgradeTrace(snapshot, _now += TimeSpan.FromSeconds(1));

        return Task.CompletedTask;
    }

    public void SaveStatus(int machineId, UpgradeStatusPayload status) => SaveAsync(machineId, new UpgradeTraceSnapshot { Status = status }, CancellationToken.None);

    public Task<SavedUpgradeTrace> LoadAsync(int machineId, DateTimeOffset? known, CancellationToken ct)
    {
        if (Failure != null) throw Failure;

        var news = _rows.TryGetValue(machineId, out var row) && row.SavedAt != known ? row : null;

        Reads.Add(news != null);

        return Task.FromResult(news);
    }

    public Task<IReadOnlyList<(int MachineId, UpgradeTraceSnapshot Snapshot)>> LoadAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<(int, UpgradeTraceSnapshot)>>(_rows.Select(r => (r.Key, r.Value.Snapshot)).ToList());
}
