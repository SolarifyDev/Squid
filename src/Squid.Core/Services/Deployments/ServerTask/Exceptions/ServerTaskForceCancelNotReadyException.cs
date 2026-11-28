namespace Squid.Core.Services.Deployments.ServerTask.Exceptions;

public class ServerTaskForceCancelNotReadyException(int taskId, TimeSpan remaining)
    : InvalidOperationException($"Task {taskId} has {Math.Max(0, remaining.TotalSeconds):F0}s remaining before it can be force-cancelled")
{
    public int TaskId { get; } = taskId;

    public TimeSpan Remaining { get; } = remaining;
}
