using Hangfire.Common;
using Hangfire.States;

namespace Squid.Core.Services.DeploymentExecution;

public interface IDeploymentTaskExecutor : IScopedDependency
{
    [DeploymentRequeueRetry(Attempts = 3)]
    Task ProcessAsync(int serverTaskId, CancellationToken ct);

    [DeploymentRequeueRetry(Attempts = 3)]
    Task ProcessAsync(int serverTaskId, CancellationToken ct, bool resume);
}

public sealed class DeploymentRequeueUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// Retries only transient queue/lock-requeue failures on <see cref="IDeploymentTaskExecutor"/> without retrying terminal deployment failures
/// (which already wrote <c>TaskState.Failed</c> and would otherwise appear Succeeded in Hangfire on retry).
/// </summary>
public sealed class DeploymentRequeueRetryAttribute : JobFilterAttribute, IElectStateFilter
{
    public int Attempts { get; set; } = 3;

    public void OnStateElection(ElectStateContext context)
    {
        if (context.CandidateState is not FailedState failedState) return;
        if (failedState.Exception is not DeploymentRequeueUnavailableException) return;

        var retryAttempt = context.GetJobParameter<int>("RetryCount") + 1;
        if (retryAttempt > Attempts) return;

        context.SetJobParameter("RetryCount", retryAttempt);
        var delay = TimeSpan.FromSeconds(Math.Min(60, 5 * retryAttempt));
        context.CandidateState = new ScheduledState(delay)
        {
            Reason = $"Retry attempt {retryAttempt} of {Attempts}: {failedState.Exception.Message}"
        };
    }
}
