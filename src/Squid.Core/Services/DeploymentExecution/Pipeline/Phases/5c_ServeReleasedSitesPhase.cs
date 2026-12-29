using Squid.Core.Extensions;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

/// <summary>
/// Serves a static site of an earlier release as a new version is served, see <see cref="ReleasedSiteScript"/>. Every deployment of a release passes here, also a rollback, a retry and one that goes on after a pause. Only the steps
/// of this run are changed, which are made from the release's snapshot each time; the snapshot stays as it is.
/// </summary>
public sealed class ServeReleasedSitesPhase(IDeploymentLifecycle lifecycle) : IDeploymentPipelinePhase
{
    public int Order => 455;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        foreach (var (step, script) in ScriptsOfPublishing(ctx.Steps))
        {
            var state = ReleasedSiteScript.StateOf(script.PropertyValue);

            if (state == SiteScriptState.Earlier) script.PropertyValue = ReleasedSiteScript.Exchange(script.PropertyValue);

            await SayAsync(state, step.Name, ct).ConfigureAwait(false);
        }
    }

    private static List<(DeploymentStepDto Step, DeploymentActionPropertyDto Script)> ScriptsOfPublishing(List<DeploymentStepDto> steps)
    {
        var owned = (steps ?? []).Where(s => !s.IsDisabled && s.Properties?.Any(p => p.PropertyName == PublishedProjectMarker.OwnedStepProperty) == true);

        return owned.SelectMany(s => s.Actions.Where(a => !a.IsDisabled).SelectMany(a => a.Properties.Where(p => p.PropertyName == SpecialVariables.Action.ScriptBody).Select(p => (s, p)))).ToList();
    }

    private Task SayAsync(SiteScriptState state, string step, CancellationToken ct) => state switch
    {
        SiteScriptState.Earlier => lifecycle.EmitAsync(new ActionPreparationNoteEvent(new DeploymentEventContext { Message = $"The step \"{step}\" was made by an earlier version of Squid. Its site is served as one made now would be: without files and folders whose name begins with a dot, except .well-known. The release itself was not changed." }), ct),
        SiteScriptState.Changed => lifecycle.EmitAsync(new ActionPreparationWarningEvent(new DeploymentEventContext { Message = $"The script of the step \"{step}\" was changed by hand where it serves the site, so it runs as it is. Files and folders whose name begins with a dot may be served with the site." }), ct),
        _ => Task.CompletedTask
    };
}
