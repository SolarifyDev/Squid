using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Https;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

/// <summary>
/// After a published app was deployed: its https address leads to its container, when its server gives one. A step of its own and no part of the app's script, because a release keeps the script it was
/// made with, and going back to an old one would lose the address. Also after a failure, which can leave another container than before. Nothing here makes a deployment fail: the app is online either way.
/// </summary>
public sealed class GiveAppAddressPhase(IAppAddresses addresses) : IDeploymentPipelinePhase
{
    public int Order => 550;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        if (AppOf(ctx) is not { } app) return;

        try
        {
            await addresses.DeployedAsync(app, !ctx.FailureEncountered, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "[Deploy] The https address of project {ProjectId} could not be set up, continuing", ctx.Project.Id);
        }
    }

    /// <summary>Null when this is no deployment of a published app, or it reaches no server.</summary>
    internal static DeployedApp AppOf(DeploymentTaskContext ctx)
    {
        if (ctx.Deployment == null || ctx.Environment == null || PublishedProjectMarker.TryParse(ctx.Project?.Json) == null) return null;
        if (ctx.AllTargetsContext.All(t => t.IsExcluded)) return null;

        // One that was left out this time still runs the app.
        var servers = ctx.AllTargetsContext.Select(t => t.Machine).Concat(ctx.ExcludedByHealthTargets ?? []).DistinctBy(m => m.Id).ToList();

        return new DeployedApp(ctx.Project, ctx.Environment, servers, ctx.ServerTaskId);
    }
}
