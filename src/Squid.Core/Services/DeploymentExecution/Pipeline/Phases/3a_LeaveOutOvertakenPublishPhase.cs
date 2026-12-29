using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

/// <summary>
/// A publish of an app that had to wait is left out when a newer one went online meanwhile. Asked here, once this run holds the app's place in the environment: no other can get online between the question and the first step.
/// Never asked for a run that goes on after a pause, which may have begun, nor for a project that publishing did not make.
/// </summary>
public sealed class LeaveOutOvertakenPublishPhase(IOvertakenPublishes overtaken) : IDeploymentPipelinePhase
{
    public int Order => 210;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        if (ctx.IsResume || PublishedProjectMarker.TryParse(ctx.Project?.Json) == null) return;

        if (await overtaken.FindNewerOnlineAsync(ctx.Deployment, ct).ConfigureAwait(false) is { } version) throw new PublishOvertakenException(version);
    }
}
