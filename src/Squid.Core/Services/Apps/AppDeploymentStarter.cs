using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Jobs;

namespace Squid.Core.Services.Apps;

public interface IAppDeploymentStarter : IScopedDependency
{
    /// <summary>
    /// Queues a deployment that Squid stored and then stopped before it queued it: nothing else would ever start it. One planned for later still starts then. Queueing one that is queued already does no harm, only the
    /// first job to come gets the task.
    /// </summary>
    Task EnsureStartedAsync(int taskId, CancellationToken ct);
}

public sealed class AppDeploymentStarter(IServerTaskDataProvider tasks, ISquidBackgroundJobClient jobs) : IAppDeploymentStarter
{
    public async Task EnsureStartedAsync(int taskId, CancellationToken ct)
    {
        var task = await tasks.GetServerTaskByIdNoTrackingAsync(taskId, ct).ConfigureAwait(false);

        if (task?.State != TaskState.Pending || !string.IsNullOrEmpty(task.JobId)) return;

        var jobId = task.QueueTime > DateTimeOffset.UtcNow
            ? jobs.Schedule<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None), task.QueueTime)
            : jobs.Enqueue<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None));

        await tasks.SetJobIdAsync(taskId, jobId, ct).ConfigureAwait(false);
    }
}
