using Squid.Core.Services.Publishing;

namespace Squid.Core.Services.Deployments.Validation.Rules;

/// <summary>Refuses a release of a published app that would start it without the files it keeps by now.</summary>
public sealed class KeptFilesValidationRule(IKeptFilesOfRelease keptFiles) : IDeploymentValidationRule
{
    public int Order => 530;

    public bool Supports(DeploymentValidationStage stage) => stage is DeploymentValidationStage.Precheck or DeploymentValidationStage.Create;

    public async Task EvaluateAsync(DeploymentValidationContext context, DeploymentValidationReport report, CancellationToken cancellationToken = default)
    {
        if (await keptFiles.FindLeftBehindAsync(context.ReleaseId, context.EnvironmentId, cancellationToken).ConfigureAwait(false) is { } leftBehind)
            report.AddBlockingIssue(DeploymentValidationIssueCode.KeptFilesLeftBehind, leftBehind);
    }
}
