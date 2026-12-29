using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

public sealed partial class PublishService
{
    // No release has this id: the progression of a release with no deployments yet.
    private const int NoRelease = 0;

    private const string ScriptShown = "(script, {0} lines)";
    private const string SecretShown = "(secret)";
    private const string SetShown = "(set)";

    // The keys of a package reference: the step shows the package itself.
    private static readonly HashSet<string> PackageKeys = [SpecialVariables.Action.PackageFeedId, SpecialVariables.Action.PackageId];

    // The preview runs the checks of PrepareAsync that only read, in the same order, so it refuses what publishing would refuse; it takes no lock and writes nothing.
    public async Task<PublishPreviewDto> PreviewAsync(PublishPackageCommand command, CancellationToken ct)
    {
        _ctx = new PublishContext { Command = command, TargetRoles = NormalizeRoles(command.TargetRoles) };

        await LoadFeedAsync(ct).ConfigureAwait(false);
        await LoadPackageAsync(ct).ConfigureAwait(false);
        await LoadProjectAsync(ct).ConfigureAwait(false);
        await FindReleaseOfThisVersionAsync(ct).ConfigureAwait(false);
        await ChoosePartsAsync(ct).ConfigureAwait(false);
        await ChooseDockerfileAsync(ct).ConfigureAwait(false);
        SelectRecipe();
        EnsureRecipeRunsParts();
        EnsureRecipeTakesDockerfile();
        await PlanVariablesAsync(ct).ConfigureAwait(false);
        await RenderPlanAsync(ct).ConfigureAwait(false);
        _ctx.InputValues = PlanInputs.Validate(_ctx.Plan, _ctx.Command.Inputs);
        await DecideAboutBuildingAgainAsync(ct).ConfigureAwait(false);
        await LookForReleaseAsync(ct).ConfigureAwait(false);
        await DecideAboutStepsAsync(isPreview: true, ct).ConfigureAwait(false);
        await EnsurePackageScriptsAreAgreedAsync(ct).ConfigureAwait(false);
        await ShowPublicValuesAsync(ct).ConfigureAwait(false);
        _ctx.Previewed = await applier.PreviewAsync(BuildApplication(), ct).ConfigureAwait(false);
        await FindReleaseAsync(ct).ConfigureAwait(false);
        await FindEnvironmentAsync(ct).ConfigureAwait(false);
        await EnsureRecipeRunsOnTargetsAsync(ct).ConfigureAwait(false);
        await FindTargetsAsync(ct).ConfigureAwait(false);
        await EnsureReleaseHasWhatIsAskedAsync(ct).ConfigureAwait(false);
        await PreviewExistingReleaseDeploymentAsync(ct).ConfigureAwait(false);
        await EnsureNewReleaseAllowedAsync(ct).ConfigureAwait(false);
        await DescribeStepsAsync(ct).ConfigureAwait(false);

        return BuildPreview();
    }

    // The names given count here whoever calls: a preview confirms nothing.
    private async Task ShowPublicValuesAsync(CancellationToken ct)
    {
        if (!IsBuiltWithoutOwnDockerfile) return;

        var review = await publicValues.ReviewAsync(_ctx.Package, ct).ConfigureAwait(false);

        publicValues.EnsureNamed(review, _ctx.Command.ConfirmedPublicNames);

        _ctx.Plan.Build.PublicValues = review.Shown;
    }

    private async Task FindReleaseAsync(CancellationToken ct)
    {
        if (_ctx.Previewed.ProjectId is not { } projectId || _ctx.Previewed.ChannelId is not { } channelId) return;

        _ctx.ExistingRelease = await releaseData.GetReleaseByVersionAsync(projectId, channelId, _ctx.Package.Version, ct).ConfigureAwait(false);
    }

    private async Task FindEnvironmentAsync(CancellationToken ct)
    {
        var environment = await readers.Environments.GetEnvironmentByIdInSpaceAsync(_ctx.Command.EnvironmentId, _ctx.Package.SpaceId, ct).ConfigureAwait(false);

        _ctx.EnvironmentName = environment?.Name ?? throw new DeploymentEntityNotFoundException("Environment", _ctx.Command.EnvironmentId);
    }

    // The enabled targets of the environment that hold a role the steps run on: the deployment would refuse to start without one.
    private async Task FindTargetsAsync(CancellationToken ct)
    {
        var roles = ProcessRoles();
        var machines = await readers.Machines.GetMachinesByFilterAsync([_ctx.Command.EnvironmentId], roles.ToHashSet(StringComparer.OrdinalIgnoreCase), ct).ConfigureAwait(false);

        _ctx.Targets = machines.Where(m => m.SpaceId == _ctx.Package.SpaceId).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();

        if (_ctx.Targets.Count == 0)
            throw new DeploymentValidationException($"The package cannot be deployed to environment {_ctx.EnvironmentName}: no enabled target there has any of the roles {string.Join(", ", roles)}. Add one, or publish to roles that have targets.");
    }

    // A version that has a release deploys that release: its deployment's own preview (lifecycle, targets, roles, health, the steps of the process it was saved
    // with) runs on it as it does when it is published.
    private async Task PreviewExistingReleaseDeploymentAsync(CancellationToken ct)
    {
        if (_ctx.ExistingRelease == null) return;

        _ctx.ReleasePreview = await deployments.PreviewDeploymentAsync(new DeploymentRequestPayload { ReleaseId = _ctx.ExistingRelease.Id, EnvironmentId = _ctx.Command.EnvironmentId }, ct).ConfigureAwait(false);

        if (_ctx.ReleasePreview.CanDeploy) return;

        if (_ctx.ReleasePreview.LifecycleId is { } lifecycleId && _ctx.ReleasePreview.BlockingReasons.Contains(DeploymentPreviewReasons.EnvironmentNotAllowed(_ctx.Command.EnvironmentId, lifecycleId, _ctx.ReleasePreview.AllowedEnvironmentIds)))
            throw new PublishEnvironmentNotAllowedException(_ctx.Command.EnvironmentId, DeploymentPreviewReasons.EnvironmentNotAllowed(_ctx.Command.EnvironmentId, lifecycleId, _ctx.ReleasePreview.AllowedEnvironmentIds));

        throw new DeploymentValidationException($"The package cannot be deployed to environment {_ctx.Command.EnvironmentId}: {string.Join("; ", _ctx.ReleasePreview.BlockingReasons.Distinct(StringComparer.OrdinalIgnoreCase))}");
    }

    // A release that does not exist yet can go only where its lifecycle lets a release with no deployments go: the check its deployment would make once it exists.
    private async Task EnsureNewReleaseAllowedAsync(CancellationToken ct)
    {
        if (_ctx.ExistingRelease != null) return;

        var lifecycleId = await NewReleaseLifecycleIdAsync(ct).ConfigureAwait(false);
        var progression = await readers.Progression.EvaluateProgressionForReleaseAsync(lifecycleId, NoRelease, ct).ConfigureAwait(false);

        if (progression.AllowedEnvironmentIds.Contains(_ctx.Command.EnvironmentId)) return;

        throw new PublishEnvironmentNotAllowedException(_ctx.Command.EnvironmentId, DeploymentPreviewReasons.EnvironmentNotAllowed(_ctx.Command.EnvironmentId, lifecycleId, progression.AllowedEnvironmentIds));
    }

    private async Task<int> NewReleaseLifecycleIdAsync(CancellationToken ct)
    {
        if (_ctx.Previewed.LifecycleId is { } created) return created;

        var lifecycle = await readers.Lifecycles.ResolveLifecycleAsync(_ctx.Previewed.ProjectId.GetValueOrDefault(), _ctx.Previewed.ChannelId.GetValueOrDefault(), ct).ConfigureAwait(false);

        return lifecycle.Id;
    }

    private List<string> ProcessRoles() => _ctx.Previewed.Plan.Steps.SelectMany(s => s.TargetRoles).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // ── The process after publishing ────────────────────────────────────────

    // As the applier leaves it: a new project gets the recipe's steps; a kept process keeps every step it has; a rebuilt one gets the recipe's steps in the place
    // of the first step publishing owned (after the others when it owned none), and every step a person added stays where it is.
    private async Task DescribeStepsAsync(CancellationToken ct)
    {
        var existing = _ctx.Previewed.ExistingSteps;
        var stored = await StoredStepsAsync(existing, ct).ConfigureAwait(false);

        _ctx.Steps = _ctx.Previewed.Process switch
        {
            PublishProcessChange.Create => RecipeSteps(),
            PublishProcessChange.Rebuild => RebuiltSteps(existing, stored),
            _ => existing.SelectMany(s => stored[s.Id]).ToList()
        };
    }

    private List<PublishPreviewStepDto> RecipeSteps() => _ctx.Previewed.Plan.Steps.SelectMany(s => s.Actions.Select(a => DescribeAction(a.Name, a.ActionType, s.TargetRoles, a.Package?.PackageId, a.Properties, PublishStepSource.Recipe))).ToList();

    private List<PublishPreviewStepDto> RebuiltSteps(List<ExistingProcessStep> existing, Dictionary<int, List<PublishPreviewStepDto>> stored)
    {
        var steps = new List<PublishPreviewStepDto>();
        var placed = false;

        foreach (var step in existing)
        {
            if (step.Owned && !placed) steps.AddRange(RecipeSteps());

            placed |= step.Owned;

            if (!step.Owned) steps.AddRange(stored[step.Id]);
        }

        if (!placed) steps.AddRange(RecipeSteps());

        return steps;
    }

    private async Task<Dictionary<int, List<PublishPreviewStepDto>>> StoredStepsAsync(List<ExistingProcessStep> existing, CancellationToken ct)
    {
        if (existing.Count == 0) return [];

        var actions = await readers.Actions.GetDeploymentActionsByStepIdsAsync(existing.Select(s => s.Id).ToList(), ct).ConfigureAwait(false);
        var properties = await readers.ActionProperties.GetDeploymentActionPropertiesByActionIdsAsync(actions.Select(a => a.Id).ToList(), ct).ConfigureAwait(false);

        return existing.ToDictionary(s => s.Id, s => actions.Where(a => a.StepId == s.Id).OrderBy(a => a.ActionOrder).Select(a => DescribeStored(s, a, properties)).ToList());
    }

    private PublishPreviewStepDto DescribeStored(ExistingProcessStep step, DeploymentAction action, List<DeploymentActionProperty> properties)
    {
        var own = properties.Where(p => p.ActionId == action.Id).ToList();
        var packageId = own.FirstOrDefault(p => p.PropertyName == SpecialVariables.Action.PackageId)?.PropertyValue ?? action.PackageId;
        var values = own.Where(p => !PackageKeys.Contains(p.PropertyName)).GroupBy(p => p.PropertyName).ToDictionary(g => g.Key, g => g.First().PropertyValue);

        return DescribeAction(action.Name, action.ActionType, step.TargetRoles, string.IsNullOrEmpty(packageId) ? null : packageId, values, step.Owned ? PublishStepSource.Publishing : PublishStepSource.Person);
    }

    private PublishPreviewStepDto DescribeAction(string name, string actionType, List<string> roles, string packageId, IReadOnlyDictionary<string, string> properties, PublishStepSource source)
    {
        var spec = readers.ActionTypes.Find(actionType);

        return new PublishPreviewStepDto
        {
            Name = name,
            Source = source,
            ActionType = actionType,
            ActionTypeName = spec?.DisplayName ?? actionType,
            TargetRoles = roles,
            PackageId = packageId,
            Properties = properties.ToDictionary(p => p.Key, p => ShownValue(spec, p.Key, p.Value))
        };
    }

    // A script is shown by its size; a secret, and a key the type's spec does not declare (so nothing says it is safe to show), only as set.
    public static string ShownValue(ActionTypeSpec spec, string key, string value)
    {
        var property = spec?.Properties.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.Ordinal));

        if (property == null) return SetShown;

        if (property.Secret) return SecretShown;

        return property.Type == ActionPropertyType.Script ? string.Format(CultureInfo.InvariantCulture, ScriptShown, LineCount(value)) : value;
    }

    /// <summary>The lines of a text as an editor counts them: a final line break ends the last line, it does not start one; CRLF is one break.</summary>
    public static int LineCount(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Length;

        return text.EndsWith('\n') ? lines - 1 : lines;
    }

    // ── The answer ──────────────────────────────────────────────────────────

    private PublishPreviewDto BuildPreview()
    {
        var preview = new PublishPreviewDto
        {
            PackageId = _ctx.Package.PackageId,
            Version = _ctx.Package.Version,
            RecipeKind = _ctx.Recipe.Kind,
            Project = new PublishPreviewProjectDto { Id = _ctx.Previewed.ProjectId, Name = _ctx.Previewed.ProjectName, IsNew = _ctx.Previewed.ProjectCreated },
            Process = _ctx.Previewed.Process,
            Steps = _ctx.Steps,
            Inputs = ShownInputs(),
            Variables = _ctx.Variables.Variables.Select(v => new PublishPreviewVariableDto { Name = v.Name, Part = v.Part, Change = v.Change, IsSensitive = v.IsSensitive, AlsoOnVariablesPage = v.AlsoOnVariablesPage }).ToList(),
            Parts = _ctx.Parts == null ? null : PartsOfApp.Changes(_ctx.PartsBefore, _ctx.Parts),
            StoredPartVariables = _ctx.Variables.StoredForParts.Count == 0 ? null : _ctx.Variables.StoredForParts,
            Build = _ctx.Plan.Build,
            TakesDockerfileAway = _ctx.Command.Dockerfile == "" && !string.IsNullOrEmpty(_ctx.DockerfileShaBefore),
            LeavesDockerfileUnused = _ctx.Dockerfile != null && !IsDockerfileRecipe(_ctx.Recipe.Kind),
            BuildsAgain = _ctx.Command.BuildAgain,
            PackageScripts = _ctx.PackageScripts,
            ChangedSteps = DescribeChangedSteps(),
            Release = DescribeRelease(),
            Deployment = new PublishPreviewDeploymentDto { EnvironmentId = _ctx.Command.EnvironmentId, EnvironmentName = _ctx.EnvironmentName, TargetRoles = ProcessRoles(), Targets = _ctx.Targets.Select(m => m.Name).ToList() }
        };

        preview.StateStamp = StampOf(preview);

        return preview;
    }

    private PublishPreviewChangedStepsDto DescribeChangedSteps() => _ctx.StepsDecision is { } decision && (decision.Keeps || decision.Replaces) ? new PublishPreviewChangedStepsDto { Names = _ctx.OwnSteps.Names, Answer = decision.Keeps ? PublishStepsAnswers.Keep : PublishStepsAnswers.Replace } : null;

    private Dictionary<string, string> ShownInputs() => _ctx.InputValues.Where(i => i.Key != PlanInputNames.BuildAgain).ToDictionary(i => i.Key, i => _ctx.Plan.Inputs.Any(p => p.Secret && string.Equals(p.Name, i.Key, StringComparison.OrdinalIgnoreCase)) ? SecretShown : i.Value);

    private PublishPreviewReleaseDto DescribeRelease()
    {
        if (_ctx.ExistingRelease == null) return new PublishPreviewReleaseDto { Version = _ctx.Package.Version, IsNew = true };

        var steps = (_ctx.ReleasePreview?.Steps ?? []).OrderBy(s => s.StepOrder).Select(s => s.IsApplicable ? s.StepName : $"{s.StepName} (skipped: {s.Reason})").ToList();

        return new PublishPreviewReleaseDto { Id = _ctx.ExistingRelease.Id, Version = _ctx.Package.Version, RefreshesVariables = RefreshesRelease(_ctx.Previewed.InputsChanged || _ctx.Variables.ChangesAnything), Steps = steps };
    }

    // Everything found, when the project and release last changed, and which targets would run it: a change to any of it between a plan's preview and its apply makes the apply drift.
    private string StampOf(PublishPreviewDto preview)
    {
        var state = new
        {
            Preview = preview,
            Project = _ctx.Previewed.ProjectLastModified,
            Release = _ctx.ExistingRelease?.LastModifiedDate,
            Targets = _ctx.Targets.Select(m => m.Id),
            _ctx.Previewed.InputsChanged
        };

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state)))).ToLowerInvariant();
    }
}
