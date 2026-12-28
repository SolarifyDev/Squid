using Squid.Core.Services.Deployments.Runbooks;

namespace Squid.Core.Services.Deployments.ServerTask;

/// <summary>
/// Execution and cancellation policy derived from a task's type so shared pipeline,
/// control, and lease-recovery services do not branch on task type names directly.
/// </summary>
public sealed record ServerTaskExecutionPolicy
{
    public static readonly ServerTaskExecutionPolicy Deployment = new()
    {
        RequireVerifiedStopProof = false,
        AllowResume = true,
        AllowGenericTaskMutations = true,
        RequireAdminForForceCancel = false
    };

    public static readonly ServerTaskExecutionPolicy Runbook = new()
    {
        RequireVerifiedStopProof = true,
        AllowResume = false,
        AllowGenericTaskMutations = false,
        RequireAdminForForceCancel = true
    };

    public bool RequireVerifiedStopProof { get; init; }
    public bool AllowResume { get; init; }
    public bool AllowGenericTaskMutations { get; init; }
    public bool RequireAdminForForceCancel { get; init; }

    public static ServerTaskExecutionPolicy ForTaskType(string serverTaskType) =>
        string.Equals(serverTaskType, RunbookTaskTypes.Runbook, StringComparison.OrdinalIgnoreCase)
            ? Runbook
            : Deployment;
}
