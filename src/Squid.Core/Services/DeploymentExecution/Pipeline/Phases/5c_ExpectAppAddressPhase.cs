using Squid.Core.Services.Publishing.Https;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

/// <summary>Before the containers of a published app change: notes that its https address has to be led to the new one. The note stays when the deployment is stopped, or Squid itself is.</summary>
public sealed class ExpectAppAddressPhase(IAppAddresses addresses) : IDeploymentPipelinePhase
{
    public int Order => 490;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        if (GiveAppAddressPhase.AppOf(ctx) is not { } app) return;

        try
        {
            await addresses.DeployingAsync(app, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "[Deploy] The https address of project {ProjectId} could not be prepared, continuing", ctx.Project.Id);
        }
    }
}
