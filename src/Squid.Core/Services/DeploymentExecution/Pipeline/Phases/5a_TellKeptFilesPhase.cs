using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.ServerVolumes;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

/// <summary>Tells the script of a published app which volumes with its files have to be on that server, each as "folder volume" on a line. Asked now and not taken from the release, which can be older than the files.</summary>
public sealed class TellKeptFilesPhase(IServerVolumeStore volumes) : IDeploymentPipelinePhase
{
    public int Order => 410;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        if (ctx.AllTargetsContext.Count == 0 || PublishedProjectMarker.TryParse(ctx.Project?.Json) == null) return;

        var known = await volumes.FindFilesAsync(ctx.Project.Id, ct).ConfigureAwait(false);

        foreach (var target in ctx.AllTargetsContext)
        {
            var here = known.Where(v => v.MachineId == target.Machine.Id && v.EnvironmentId == ctx.Deployment.EnvironmentId).Select(v => $"{v.Folder} {v.Volume}").ToList();

            if (here.Count > 0) target.EndpointVariables.Add(EndpointVariableFactory.Make(KeptFiles.KnownVariable, string.Join('\n', here)));
        }
    }
}
