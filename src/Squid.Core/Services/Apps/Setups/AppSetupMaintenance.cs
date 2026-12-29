using Squid.Core.Services.Apps.Sources;
using Squid.Core.Settings.Apps;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupMaintenance : IScopedDependency
{
    /// <summary>The net under everything that wakes a run: whatever was missed because a server stopped is found here within a minute.</summary>
    Task SweepAsync(CancellationToken ct);

    /// <summary>A deployment's task may be over: if it is, the run that waits for it goes on. The task has already ended by then, so a failure here is only logged.</summary>
    Task ContinueAfterTaskAsync(int taskId, CancellationToken ct);

    Task DeleteFinishedAsync(CancellationToken ct);
}

public sealed class AppSetupMaintenance(IAppSetupStore store, IAppSetupDataProvider data, IAppSetupQueue queue, IAppSourceStore sources, AppSetupSetting setting) : IAppSetupMaintenance
{
    private const int DuePerSweep = 200;

    // Longer ago than any run; far more would be a date the database does not have.
    private const int LongestInDays = 365_000;

    public async Task SweepAsync(CancellationToken ct)
    {
        await store.EndInterruptedAsync(setting.MaxFailures, ct).ConfigureAwait(false);
        await store.WakeAllAsync(ct).ConfigureAwait(false);
        await sources.EmptyFinishedAsync(ct).ConfigureAwait(false);
        await sources.DeleteUnusedAsync(setting.KeepUnusedSource, ct).ConfigureAwait(false);

        foreach (var runId in await store.FindDueAsync(DuePerSweep, ct).ConfigureAwait(false)) queue.Continue(runId);
    }

    public async Task ContinueAfterTaskAsync(int taskId, CancellationToken ct)
    {
        try
        {
            foreach (var runId in await store.WakeByTaskAsync(taskId, ct).ConfigureAwait(false)) queue.Continue(runId);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "The app setup runs that wait for task {TaskId} could not be woken; the next sweep finds them", taskId);
        }
    }

    public async Task DeleteFinishedAsync(CancellationToken ct)
    {
        foreach (var spaceId in await store.FindSpacesWithFinishedAsync(ct).ConfigureAwait(false))
        {
            var policy = await data.GetRetentionPolicyAsync(spaceId, ct).ConfigureAwait(false);

            while (await DeleteBatchAsync(spaceId, policy, ct).ConfigureAwait(false) == setting.CleanUpBatch) { }
        }
    }

    private Task<int> DeleteBatchAsync(int spaceId, RunbookRunRetentionPolicy policy, CancellationToken ct) => policy?.Mode switch
    {
        RunbookRunRetentionMode.Forever => Task.FromResult(0),
        RunbookRunRetentionMode.Runs => store.DeleteAllButLastAsync(spaceId, policy.Quantity.Value, setting.CleanUpBatch, ct),
        RunbookRunRetentionMode.Days => store.DeleteFinishedAsync(spaceId, TimeSpan.FromDays(Math.Min(policy.Quantity.Value, LongestInDays)), setting.CleanUpBatch, ct),
        _ => store.DeleteFinishedAsync(spaceId, setting.KeepFinished, setting.CleanUpBatch, ct)
    };
}
