using System.Text.Json;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Previewers.Deployments;

/// <summary>
/// A deployment's preview: the checks creating it makes before it writes anything (the release and environment exist, the lifecycle lets the
/// release go to the environment, the targets and roles its steps need, which steps run or are skipped), run by the deployment service on the
/// payload it would store. Each blocking reason is a blocker under a stable code and the whole preview is the rich content. Its environment is
/// a declared target, so it adds no other.
/// </summary>
public sealed class CreateDeploymentPreviewer(IDeploymentService deployments) : OperationPreviewer<CreateDeploymentCommand>
{
    private static readonly JsonSerializerOptions RichOptions = new(JsonSerializerDefaults.Web);

    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(CreateDeploymentCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        var result = await deployments.PreviewCreateDeploymentAsync(command, ct).ConfigureAwait(false);

        preview.Blockers.AddRange(BlockersOf(command, result));
        preview.Rich = JsonSerializer.SerializeToElement(result, RichOptions);

        return [];
    }

    public static List<PlanIssueDto> BlockersOf(CreateDeploymentCommand command, DeploymentPreviewResult result) => result.BlockingReasons.Select(reason => new PlanIssueDto { Code = CodeOf(command, result, reason), Message = reason }).ToList();

    private static string CodeOf(CreateDeploymentCommand command, DeploymentPreviewResult result, string reason)
    {
        if (reason == DeploymentPreviewReasons.ReleaseNotFound(command.ReleaseId)) return PlanIssueCodes.ReleaseNotFound;

        if (reason == DeploymentPreviewReasons.EnvironmentNotFound(command.EnvironmentId)) return PlanIssueCodes.EnvironmentNotFound;

        return IsLifecycleRefusal(command, result, reason) ? PlanIssueCodes.EnvironmentNotAllowedByLifecycle : PlanIssueCodes.DeploymentBlocked;
    }

    private static bool IsLifecycleRefusal(CreateDeploymentCommand command, DeploymentPreviewResult result, string reason) => result.LifecycleId is { } lifecycleId && reason == DeploymentPreviewReasons.EnvironmentNotAllowed(command.EnvironmentId, lifecycleId, result.AllowedEnvironmentIds);
}
