using System.Runtime.CompilerServices;
using System.Text.Json;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.LiveEvents;
using Squid.Message.Models.LiveEvents;
using Squid.Message.Models.Machines;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Services.Machines.Upgrade;

/// <summary>Follows what a machine reports of its latest agent upgrade, as this server has it in memory (<see cref="IUpgradeEventTimelineStore"/>).</summary>
public interface IMachineUpgradeFeed : IScopedDependency
{
    /// <summary>All of it at once, now and each time it changed, until <paramref name="ct"/> is cancelled: it is small, and the next upgrade starts it over. Who may read the machine is for the caller to ask.</summary>
    IAsyncEnumerable<LiveEvent> FollowAsync(int machineId, CancellationToken ct);
}

public sealed class MachineUpgradeFeed(IUpgradeEventTimelineStore store, ILiveWatcher watcher, LiveEventSetting setting) : IMachineUpgradeFeed
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async IAsyncEnumerable<LiveEvent> FollowAsync(int machineId, [EnumeratorCancellation] CancellationToken ct)
    {
        using var changes = watcher.Watch(LiveTopic.MachineUpgrade(machineId));

        byte[] sent = null;

        while (true)
        {
            var now = Read(machineId);

            if (sent == null || !now.AsSpan().SequenceEqual(sent)) yield return new LiveEvent(LiveEventNames.Snapshot, null, sent = now);

            await changes.WaitAsync(setting.FallbackRead, ct).ConfigureAwait(false);
        }
    }

    private byte[] Read(int machineId) => JsonSerializer.SerializeToUtf8Bytes(new MachineUpgradeLiveDto { Events = store.Get(machineId).Select(ToDto).ToList(), Log = store.GetLog(machineId) }, Json);

    internal static UpgradeEventDto ToDto(UpgradeEvent e) => new() { Timestamp = e.Timestamp, Phase = e.Phase, Kind = e.Kind, Message = e.Message };
}
