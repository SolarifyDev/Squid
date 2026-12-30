using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Publishing.Parts;

namespace Squid.Core.Services.Deployments.Validation.Rules;

/// <summary>Refuses a release of a published app that would start beside the parts the app has by now.</summary>
public sealed class RunningPartsValidationRule(IRunningParts parts, IReleaseDataProvider releases) : IDeploymentValidationRule
{
    public int Order => 520;

    public bool Supports(DeploymentValidationStage stage) => stage is DeploymentValidationStage.Precheck or DeploymentValidationStage.Create;

    public async Task EvaluateAsync(DeploymentValidationContext context, DeploymentValidationReport report, CancellationToken cancellationToken = default)
    {
        var machines = new DeploymentTargetFinder.DeploymentMachineSelection { SpecificMachineIds = context.SpecificMachineIds, ExcludedMachineIds = context.ExcludedMachineIds };
        var servers = await parts.FindLeftAloneAsync(context.ReleaseId, new PartsDestination(context.EnvironmentId, machines), cancellationToken).ConfigureAwait(false);

        if (servers.Count == 0) return;

        var release = await releases.GetReleaseByIdAsync(context.ReleaseId, cancellationToken).ConfigureAwait(false);

        report.AddBlockingIssue(DeploymentValidationIssueCode.PartsStillRunning, RunningParts.Describe(release?.Version, servers));
    }
}
