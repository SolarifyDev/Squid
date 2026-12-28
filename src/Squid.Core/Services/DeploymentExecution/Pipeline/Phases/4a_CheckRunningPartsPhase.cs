using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Publishing.Parts;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

/// <summary>Asked when the deployment was created, and again now: one that was queued before it may have started the parts since.</summary>
public sealed class CheckRunningPartsPhase(IRunningParts parts) : IDeploymentPipelinePhase
{
    public int Order => 310;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        var destination = new PartsDestination(ctx.Deployment.EnvironmentId, DeploymentTargetFinder.ParseTargetSelection(ctx.Deployment.Json), ctx.Deployment.Id);
        var servers = await parts.FindLeftAloneAsync(ctx.Project, ctx.ProcessSnapshot?.Data, destination, ct).ConfigureAwait(false);

        if (servers.Count > 0) throw new DeploymentValidationException(RunningParts.Describe(ctx.Release?.Version, servers));
    }
}
