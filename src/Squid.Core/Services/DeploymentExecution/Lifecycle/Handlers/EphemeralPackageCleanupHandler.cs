using Squid.Core.Services.Packages.BuiltIn.Ephemeral;

namespace Squid.Core.Services.DeploymentExecution.Lifecycle.Handlers;

/// <summary>
/// When a deployment ends (Success, Failed or Cancelled), removes the stored files of the ephemeral built-in versions its release selects, once no other deployment
/// using them is still running. A pause removes nothing: the resumed run acquires its packages again. The terminal events are emitted only after the outcome is
/// written, and the publisher isolates handler failures, so this can never change the deployment's outcome; what it misses, the daily backstop removes.
/// </summary>
public sealed class EphemeralPackageCleanupHandler(IBuiltInEphemeralPackageService ephemeral) : DeploymentLifecycleHandlerBase
{
    // After the activity logger and the audit handler, with the other end-of-deployment cleanup.
    public override int Order => 1900;

    protected override Task OnDeploymentSucceededAsync(DeploymentEventContext ctx, CancellationToken ct) => ReleaseAsync(ct);

    protected override Task OnDeploymentFailedAsync(DeploymentEventContext ctx, CancellationToken ct) => ReleaseAsync(ct);

    protected override Task OnDeploymentCancelledAsync(DeploymentEventContext ctx, CancellationToken ct) => ReleaseAsync(ct);

    private Task ReleaseAsync(CancellationToken ct)
    {
        if (Ctx?.Deployment == null) return Task.CompletedTask;

        return ephemeral.ReleaseAfterDeploymentAsync(Ctx.Deployment.Id, ct);
    }
}
