using Squid.Core.Services.Deployments.Runbooks;

namespace Squid.Core.Services.DeploymentExecution.Runbooks;

public sealed class RunbookExecutionHeartbeat(ILifetimeScope lifetimeScope) : IScopedDependency
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public async Task RunAsync(int taskId, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);

        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    // Use a separate DbContext from the worker's in-flight operations.
                    await using var scope = lifetimeScope.BeginLifetimeScope();
                    if (!await scope.Resolve<IRunbookRunDataProvider>()
                            .RefreshExecutionHeartbeatAsync(taskId, ct).ConfigureAwait(false))
                        return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning(ex, "Failed to refresh Runbook task {TaskId} heartbeat", taskId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
