using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Https;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

/// <summary>
/// After a published app is online: its https address leads to the new container, when its server gives one. A step of its own and no part of the app's script, because a release keeps the script it was
/// made with, and going back to an old one would lose the address. The app is online either way, so nothing here makes a deployment fail.
/// </summary>
public sealed class GiveAppAddressPhase(IAppAddresses addresses) : IDeploymentPipelinePhase
{
    public int Order => 550;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        if (ctx.FailureEncountered || ctx.Deployment == null || ctx.Environment == null || PublishedProjectMarker.TryParse(ctx.Project?.Json) == null) return;
        if (ctx.AllTargetsContext.All(t => t.IsExcluded)) return;

        // One that was left out this time still runs the app.
        var servers = ctx.AllTargetsContext.Select(t => t.Machine).Concat(ctx.ExcludedByHealthTargets ?? []).DistinctBy(m => m.Id).ToList();

        try
        {
            await addresses.DeployedAsync(ctx.Project, ctx.Environment, servers, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "[Deploy] The https address of project {ProjectId} could not be set up, continuing", ctx.Project.Id);
        }
    }
}
