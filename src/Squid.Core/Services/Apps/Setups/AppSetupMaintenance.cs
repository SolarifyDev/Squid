using Squid.Core.Settings.Apps;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupMaintenance : IScopedDependency
{
    /// <summary>The net under everything that wakes a run: whatever was missed because a server stopped is found here within a minute.</summary>
    Task SweepAsync(CancellationToken ct);

    /// <summary>A deployment's task is over: the run that waits for it goes on.</summary>
    Task ContinueAfterTaskAsync(int taskId, CancellationToken ct);

    Task DeleteFinishedAsync(CancellationToken ct);
}

public sealed class AppSetupMaintenance(IAppSetupStore store, IAppSetupQueue queue, AppSetupSetting setting) : IAppSetupMaintenance
{
    private const int DuePerSweep = 200;

    public async Task SweepAsync(CancellationToken ct)
    {
        await store.EndInterruptedAsync(setting.MaxFailures, ct).ConfigureAwait(false);
        await store.WakeAllAsync(ct).ConfigureAwait(false);

        foreach (var runId in await store.FindDueAsync(DuePerSweep, ct).ConfigureAwait(false)) queue.Continue(runId);
    }

    public async Task ContinueAfterTaskAsync(int taskId, CancellationToken ct)
    {
        foreach (var runId in await store.WakeByTaskAsync(taskId, ct).ConfigureAwait(false)) queue.Continue(runId);
    }

    public async Task DeleteFinishedAsync(CancellationToken ct)
    {
        int deleted;

        do
        {
            deleted = await store.DeleteFinishedAsync(setting.KeepFinished, setting.CleanUpBatch, ct).ConfigureAwait(false);
        }
        while (deleted == setting.CleanUpBatch);
    }
}
