using System.Runtime.CompilerServices;
using System.Text.Json;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.LiveEvents;
using Squid.Message.Models.LiveEvents;
using Squid.Message.Models.Machines;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Services.Machines.Upgrade;

/// <summary>Follows what a machine reports of its latest agent upgrade, whichever server hears it: it is read from where they all save it (<see cref="IUpgradeTracePersistence"/>).</summary>
public interface IMachineUpgradeFeed : IScopedDependency
{
    /// <summary>All of it at once, now and each time it changed, until <paramref name="ct"/> is cancelled: it is small, and the next upgrade starts it over. Who may read the machine is for the caller to ask.</summary>
    IAsyncEnumerable<LiveEvent> FollowAsync(int machineId, CancellationToken ct);
}

public sealed class MachineUpgradeFeed(ILifetimeScope services, ILiveWatcher watcher, LiveEventSetting setting) : IMachineUpgradeFeed
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async IAsyncEnumerable<LiveEvent> FollowAsync(int machineId, [EnumeratorCancellation] CancellationToken ct)
    {
        using var changes = watcher.Watch(LiveTopic.MachineUpgrade(machineId));

        SavedUpgradeTrace known = null;
        byte[] sent = null;

        while (true)
        {
            var news = await TryReadAsync(machineId, known, ct).ConfigureAwait(false);

            known = news ?? known;

            var now = Serialize(known?.Snapshot ?? new UpgradeTraceSnapshot());

            if (sent == null || !now.AsSpan().SequenceEqual(sent)) yield return new LiveEvent(LiveEventNames.Snapshot, null, sent = now);

            await changes.WaitAsync(setting.FallbackRead, ct).ConfigureAwait(false);
        }
    }

    // In a scope of its own, so that a stream that stays open for hours holds no database context. A failed read changes nothing: the next one asks for the same.
    private async Task<SavedUpgradeTrace> TryReadAsync(int machineId, SavedUpgradeTrace known, CancellationToken ct)
    {
        try
        {
            await using var scope = services.BeginLifetimeScope();

            return await scope.Resolve<IUpgradeTracePersistence>().LoadAsync(machineId, known?.SavedAt, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "Live events: the upgrade of machine {MachineId} could not be read and is tried again", machineId);

            return null;
        }
    }

    private static byte[] Serialize(UpgradeTraceSnapshot trace) => JsonSerializer.SerializeToUtf8Bytes(new MachineUpgradeLiveDto { Events = trace.Events.Select(ToDto).ToList(), Log = trace.Log }, Json);

    internal static UpgradeEventDto ToDto(UpgradeEvent e) => new() { Timestamp = e.Timestamp, Phase = e.Phase, Kind = e.Kind, Message = e.Message };
}
