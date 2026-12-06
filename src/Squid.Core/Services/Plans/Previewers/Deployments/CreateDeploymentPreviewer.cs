using System.Text.Json;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Previewers.Deployments;

/// <summary>
/// A deployment's preview: the checks creating it makes before it writes anything (the release and environment exist, the lifecycle lets the
/// release go to the environment, the targets and roles its steps need, which steps run or are skipped), run by the deployment service on the
/// payload it would store. Each blocking reason is a blocker under a stable code and the whole preview is the rich content. Its environment is
/// a declared target, so it adds no other. A prompted variable the run would refuse the deployment without blocks the plan (the deployment
/// service only describes it, so a direct create keeps failing at the run as it always did), and an AI agent that wrote a sensitive prompted
/// variable's value into <c>formValues</c> is refused: that value went through the model.
/// </summary>
public sealed class CreateDeploymentPreviewer(IDeploymentService deployments, ICallerOriginAccessor origin) : OperationPreviewer<CreateDeploymentCommand>
{
    private static readonly JsonSerializerOptions RichOptions = new(JsonSerializerDefaults.Web);

    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(CreateDeploymentCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        var result = await deployments.PreviewCreateDeploymentAsync(command, ct).ConfigureAwait(false);

        preview.Blockers.AddRange(BlockersOf(command, result));
        preview.Blockers.AddRange(PromptBlockersOf(command, result, origin.IsAiAgent));
        preview.Rich = JsonSerializer.SerializeToElement(result, RichOptions);

        return [];
    }

    public static List<PlanIssueDto> BlockersOf(CreateDeploymentCommand command, DeploymentPreviewResult result) => result.BlockingReasons.Select(reason => new PlanIssueDto { Code = CodeOf(command, result, reason), Message = reason }).ToList();

    public static List<PlanIssueDto> PromptBlockersOf(CreateDeploymentCommand command, DeploymentPreviewResult result, bool isAiAgent)
    {
        var prompted = result.PromptedVariables ?? [];
        var blockers = prompted.Where(p => isAiAgent && p.IsSensitive && HasPlainValue(command, p.Name)).Select(WrittenOut).ToList();
        var missing = prompted.Where(p => p.IsMissing).ToList();

        if (missing.Count > 0) blockers.Add(new PlanIssueDto { Code = PlanIssueCodes.PromptedVariableMissing, Message = $"The deployment needs a value for its prompted variable(s) {string.Join(", ", missing.Select(Describe))}" });

        return blockers;
    }

    private static bool HasPlainValue(CreateDeploymentCommand command, string name) => command.FormValues != null && command.FormValues.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value);

    private static PlanIssueDto WrittenOut(DeploymentPromptedVariableResult prompted) => new() { Code = PlanIssueCodes.SecretInPlainArgument, Field = $"/body/formValues/{prompted.Name.Replace("~", "~0").Replace("/", "~1")}", Message = $"{prompted.Name} is a sensitive prompted variable written out in formValues; put it in sensitiveFormValues as {{\"$secret\": \"new\", \"label\": \"{prompted.Label}\"}} and the user enters it in Squid" };

    private static string Describe(DeploymentPromptedVariableResult prompted) => prompted.IsSensitive ? $"'{prompted.Label}' ({prompted.Name}, sensitive: in sensitiveFormValues as a {{\"$secret\": \"new\"}})" : $"'{prompted.Label}' ({prompted.Name}, in formValues)";

    private static string CodeOf(CreateDeploymentCommand command, DeploymentPreviewResult result, string reason)
    {
        if (reason == DeploymentPreviewReasons.ReleaseNotFound(command.ReleaseId)) return PlanIssueCodes.ReleaseNotFound;

        if (reason == DeploymentPreviewReasons.EnvironmentNotFound(command.EnvironmentId)) return PlanIssueCodes.EnvironmentNotFound;

        return IsLifecycleRefusal(command, result, reason) ? PlanIssueCodes.EnvironmentNotAllowedByLifecycle : PlanIssueCodes.DeploymentBlocked;
    }

    private static bool IsLifecycleRefusal(CreateDeploymentCommand command, DeploymentPreviewResult result, string reason) => result.LifecycleId is { } lifecycleId && reason == DeploymentPreviewReasons.EnvironmentNotAllowed(command.EnvironmentId, lifecycleId, result.AllowedEnvironmentIds);
}
