using System.Text.Json;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Deployments.Exceptions;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Previewers.Deployments;

/// <summary>
/// A deployment's preview: the checks creating it makes before it writes anything (the release is the version the caller named, the release and environment exist, the lifecycle lets the
/// release go to the environment, the targets and roles its steps need, which steps run or are skipped), run by the deployment service on the
/// payload it would store. Each blocking reason is a blocker under a stable code and the whole preview is the rich content. Its environment is
/// a declared target, and it adds the environments of every machine it would run on (a machine in a protected environment too is reached by it).
/// A prompted variable the run would refuse the deployment without blocks the plan (the deployment service only describes it, so a direct create keeps failing at the run as it always did), and an AI agent that wrote a sensitive prompted
/// variable's value into <c>formValues</c> is refused: that value went through the model.
/// </summary>
public sealed class CreateDeploymentPreviewer(IDeploymentService deployments, ICallerOriginAccessor origin, IEnvironmentReach reach) : OperationPreviewer<CreateDeploymentCommand>
{
    private static readonly JsonSerializerOptions RichOptions = new(JsonSerializerDefaults.Web);

    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(CreateDeploymentCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        var result = await PreviewOrRefuseAsync(command, preview, ct).ConfigureAwait(false);

        if (result == null) return [];

        preview.Details.AddRange(DetailsOf(command, result));
        preview.Blockers.AddRange(BlockersOf(command, result));
        preview.Blockers.AddRange(PromptBlockersOf(command, result, origin.IsAiAgent));
        preview.Rich = JsonSerializer.SerializeToElement(result, RichOptions);

        return await ReachedEnvironmentsAsync(result, ct).ConfigureAwait(false);
    }

    // The release is another version than the caller named: the one blocker, as the create would refuse it, and nothing more is read.
    private async Task<DeploymentPreviewResult> PreviewOrRefuseAsync(CreateDeploymentCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        try
        {
            return await deployments.PreviewCreateDeploymentAsync(command, ct).ConfigureAwait(false);
        }
        catch (ReleaseVersionMismatchException ex)
        {
            preview.Blockers.Add(new PlanIssueDto { Code = PlanIssueCodes.ReleaseVersionMismatch, Field = nameof(CreateDeploymentCommand.ReleaseId), Message = ex.Message });

            return null;
        }
    }

    // A machine is in every environment it is placed in, and a script of the deployment runs on it whichever environment the deployment is for: the machines it would really run
    // on (the targets its applicable steps matched, after the machines chosen or left out) reach those environments, as the same reach answers for a machine anywhere else.
    private async Task<IReadOnlyCollection<int>> ReachedEnvironmentsAsync(DeploymentPreviewResult result, CancellationToken ct)
    {
        var machines = result.Steps.Where(step => step.IsApplicable).SelectMany(step => step.MatchedTargets).Select(target => target.MachineId).Distinct().ToList();

        if (machines.Count == 0) return [];

        return await reach.EnvironmentIdsAsync(machines.Select(id => (ResourceKind.Machine, id)), ct).ConfigureAwait(false);
    }

    /// <summary>What the deployment will do, one line each, as a person reads it before confirming: from what the server holds, every value cleaned and cut. A release or environment that is missing is left to its blocker.</summary>
    public static IEnumerable<string> DetailsOf(CreateDeploymentCommand command, DeploymentPreviewResult result)
    {
        if (result.ReleaseVersion == null || result.EnvironmentName == null) yield break;

        yield return $"Deploy release {V(result.ReleaseVersion)} of project \"{V(result.ProjectName)}\" (#{result.ProjectId}) to environment \"{V(result.EnvironmentName)}\" (#{command.EnvironmentId})";

        foreach (var line in DeploymentRequestDetails.Of(command, result)) yield return line;

        var targets = TargetsLine(result);

        if (targets != null) yield return targets;

        var steps = StepsLine(result);

        if (steps != null) yield return steps;

        if (!string.IsNullOrEmpty(result.CurrentReleaseVersion)) yield return $"Currently in {V(result.EnvironmentName)}: {V(result.CurrentReleaseVersion)}";
    }

    private static string TargetsLine(DeploymentPreviewResult result)
    {
        var applicable = result.Steps.Where(step => step.IsApplicable).ToList();
        var targets = applicable.SelectMany(step => step.MatchedTargets).DistinctBy(target => target.MachineId).ToList();

        if (targets.Count > 0) return $"Runs on {targets.Count} deployment target{(targets.Count == 1 ? string.Empty : "s")}: {NamesOf(targets.Select(target => target.MachineName).ToList())}";

        return applicable.Count > 0 && applicable.All(step => step.IsRunOnServer || step.IsStepLevelOnly) ? "Runs on the Squid server; no deployment targets" : null;
    }

    private static string StepsLine(DeploymentPreviewResult result)
    {
        if (result.Steps.Count == 0) return null;

        var runs = result.Steps.Where(step => step.IsApplicable).Select(step => step.StepName).ToList();
        var notApplicable = result.Steps.Where(step => !step.IsApplicable && !step.IsSkippedByRequest).Select(step => step.StepName).ToList();

        var parts = new List<string>();

        if (runs.Count > 0) parts.Add($"{runs.Count} will run ({NamesOf(runs)})");

        if (notApplicable.Count > 0) parts.Add($"{notApplicable.Count} not applicable ({AllNamesOf(notApplicable)})");

        return parts.Count == 0 ? null : $"Steps: {string.Join(", ", parts)}";
    }

    private const int NamesListed = 3;

    private static string NamesOf(IReadOnlyList<string> names)
    {
        var listed = string.Join(", ", names.Take(NamesListed).Select(name => $"\"{V(name)}\""));

        return names.Count > NamesListed ? $"{listed} and {names.Count - NamesListed} more" : listed;
    }

    // Every step that is left out is named: what a deployment does not do is as much a part of what it does as what it does.
    private static string AllNamesOf(IReadOnlyList<string> names) => string.Join(", ", names.Select(name => $"\"{V(name)}\""));

    private static string V(string value) => PersonText.Value(value);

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
