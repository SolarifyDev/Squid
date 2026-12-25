using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.Machines;

namespace Squid.Core.Services.Machines.Upgrade;

/// <summary>What the machine last reported of an upgrade, and the upgrade Squid is sending it now; null when there is none.</summary>
public sealed record MachineUpgradePulse(UpgradeTraceSnapshot Trace, UpgradeDispatchMetadata Dispatch);

/// <summary>The look at a machine's upgrade that every call waiting for it on this server shares.</summary>
public interface IMachineUpgradePulses
{
    /// <summary>The upgrade as read after this call was made.</summary>
    Task<MachineUpgradePulse> ReadAsync(int machineId, CancellationToken ct);
}

public sealed class MachineUpgradePulses : IMachineUpgradePulses, ISingletonDependency
{
    private readonly ILifetimeScope _services;
    private readonly SharedReads<int, MachineUpgradePulse> _reads;

    public MachineUpgradePulses(ILifetimeScope services, MachineUpgradeWaitSetting setting)
    {
        _services = services;
        _reads = new SharedReads<int, MachineUpgradePulse>(ReadOnceAsync, () => TimeSpan.FromMilliseconds(setting.ReadGapMilliseconds));
    }

    public Task<MachineUpgradePulse> ReadAsync(int machineId, CancellationToken ct) => _reads.ReadAsync(machineId, ct);

    // Who sends it is read first: an upgrade that ends in between is then seen as ended, not as one nobody ever sent.
    private async Task<MachineUpgradePulse> ReadOnceAsync(int machineId)
    {
        await using var scope = _services.BeginLifetimeScope();

        var dispatch = await TryReadDispatchAsync(scope, machineId).ConfigureAwait(false);
        var saved = await scope.Resolve<IUpgradeTracePersistence>().LoadAsync(machineId, null, CancellationToken.None).ConfigureAwait(false);

        return new MachineUpgradePulse(saved?.Snapshot ?? new UpgradeTraceSnapshot(), dispatch);
    }

    // It is a note in Redis. Without it the machine's own report still says how the upgrade goes.
    private static async Task<UpgradeDispatchMetadata> TryReadDispatchAsync(ILifetimeScope scope, int machineId)
    {
        try
        {
            return await scope.Resolve<IUpgradeDispatchMetadataStore>().ReadAsync(machineId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Whether an upgrade is being sent to machine {MachineId} could not be read", machineId);

            return null;
        }
    }
}
