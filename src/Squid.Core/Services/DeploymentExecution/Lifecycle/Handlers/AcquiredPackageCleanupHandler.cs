using Squid.Core.Services.DeploymentExecution.Packages.Cleanup;

namespace Squid.Core.Services.DeploymentExecution.Lifecycle.Handlers;

/// <summary>
/// Removes the server's working copies of the packages a deployment acquired once the deployment has ended (Success, Failed or Cancelled), then sweeps the folders that
/// earlier deployments left behind (a crash, a run whose lease moved to another server, a task the reaper ended). A pause keeps the copies: a resumed run may still
/// need them. The terminal events are emitted only after the outcome is written, and the publisher isolates handler failures, so a cleanup that fails can never change
/// the deployment's outcome.
/// </summary>
public sealed class AcquiredPackageCleanupHandler(IAcquiredPackageCleaner cleaner) : DeploymentLifecycleHandlerBase
{
    // After the activity logger and the audit handler: cleanup is the last thing that happens to a deployment.
    public override int Order => 2000;

    protected override Task OnDeploymentSucceededAsync(DeploymentEventContext ctx, CancellationToken ct) => CleanUpAsync(ct);

    protected override Task OnDeploymentFailedAsync(DeploymentEventContext ctx, CancellationToken ct) => CleanUpAsync(ct);

    protected override Task OnDeploymentCancelledAsync(DeploymentEventContext ctx, CancellationToken ct) => CleanUpAsync(ct);

    private async Task CleanUpAsync(CancellationToken ct)
    {
        if (Ctx?.Deployment != null)
            cleaner.RemoveCopies(Ctx.Deployment.Id, Ctx.AcquiredPackages.Values.Union(Ctx.AcquiredReleasePackages.Values));

        await cleaner.SweepEndedAsync(ct).ConfigureAwait(false);
    }
}
