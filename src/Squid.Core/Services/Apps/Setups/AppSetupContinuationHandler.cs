using Squid.Core.Services.DeploymentExecution.Lifecycle;

namespace Squid.Core.Services.Apps.Setups;

/// <summary>When a deployment ends, the run that waits for it goes on at once instead of at the next sweep. The end is written before it is announced, and a failure here cannot change it.</summary>
public sealed class AppSetupContinuationHandler(IAppSetupMaintenance setups) : DeploymentLifecycleHandlerBase
{
    public override int Order => 1910;

    protected override Task OnDeploymentSucceededAsync(DeploymentEventContext ctx, CancellationToken ct) => ContinueAsync(ct);

    protected override Task OnDeploymentFailedAsync(DeploymentEventContext ctx, CancellationToken ct) => ContinueAsync(ct);

    protected override Task OnDeploymentCancelledAsync(DeploymentEventContext ctx, CancellationToken ct) => ContinueAsync(ct);

    private Task ContinueAsync(CancellationToken ct) => Ctx?.Deployment?.TaskId is { } taskId ? setups.ContinueAfterTaskAsync(taskId, ct) : Task.CompletedTask;
}
