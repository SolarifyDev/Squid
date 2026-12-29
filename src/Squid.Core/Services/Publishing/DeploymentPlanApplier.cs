using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Models.Publishing;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Publishing;

public interface IDeploymentPlanApplier : IScopedDependency
{
    /// <summary>
    /// Makes the package's project and deployment process match the plan, through the ordinary project and step services. The project is found by the marker publishing
    /// leaves in it, or created; the steps publishing owns are rebuilt only when the plan's fingerprint differs from the one recorded, so publishing the same package again changes nothing
    /// structural. Steps a person added are kept, the roles other environments deploy to are never changed, and a version that already has a release leaves the process as that release was made with it.
    /// </summary>
    Task<AppliedPlan> ApplyAsync(PlanApplication application, CancellationToken ct);

    /// <summary>
    /// What <see cref="ApplyAsync"/> would do, found by the same checks without writing anything: the project it finds or would create (its name free, its group and
    /// lifecycle found, the caller allowed on them), and whether the process would be created, rebuilt or kept. Throws what the apply would throw for the same reasons.
    /// </summary>
    Task<PlanApplicationPreview> PreviewAsync(PlanApplication application, CancellationToken ct);
}

public sealed class DeploymentPlanApplier(IProjectService projects, IProjectDataProvider projectData, IPublishedProjectDataProvider publishedProjects, IDeploymentStepService steps, IDeploymentStepDataProvider stepData, IDeploymentStepPropertyDataProvider stepProperties, IReleaseDataProvider releaseData, IChannelDataProvider channels, IResourceScopeGuard scopeGuard) : IDeploymentPlanApplier
{
    private ApplierContext _ctx;

    public async Task<AppliedPlan> ApplyAsync(PlanApplication application, CancellationToken ct)
    {
        _ctx = new ApplierContext { Application = application, Plan = application.Plan };

        await LoadExistingProjectAsync(ct).ConfigureAwait(false);
        await EnsureExistingProjectInScopeAsync(ct).ConfigureAwait(false);
        await EnsureProjectAsync(ct).ConfigureAwait(false);
        await ResolveChannelAsync(ct).ConfigureAwait(false);
        await LoadOwnedStepsAsync(ct).ConfigureAwait(false);
        KeepTheRolesOtherEnvironmentsUse();
        await SyncProcessAsync(ct).ConfigureAwait(false);
        await FindPackageActionsAsync(ct).ConfigureAwait(false);
        await ApplyInputsAsync(ct).ConfigureAwait(false);

        return BuildResult();
    }

    public async Task<PlanApplicationPreview> PreviewAsync(PlanApplication application, CancellationToken ct)
    {
        _ctx = new ApplierContext { Application = application, Plan = application.Plan };

        await LoadExistingProjectAsync(ct).ConfigureAwait(false);
        await EnsureExistingProjectInScopeAsync(ct).ConfigureAwait(false);

        if (_ctx.Project == null) return await PreviewNewProjectAsync(ct).ConfigureAwait(false);

        await ResolveChannelAsync(ct).ConfigureAwait(false);
        await LoadOwnedStepsAsync(ct).ConfigureAwait(false);
        KeepTheRolesOtherEnvironmentsUse();

        return await PreviewExistingProjectAsync(ct).ConfigureAwait(false);
    }

    private async Task<PlanApplicationPreview> PreviewNewProjectAsync(CancellationToken ct)
    {
        var name = NewProjectName();

        await EnsureProjectNameFreeAsync(name, ct).ConfigureAwait(false);

        var model = await BuildProjectModelAsync(name, ct).ConfigureAwait(false);

        return new PlanApplicationPreview { ProjectName = name, ProjectCreated = true, LifecycleId = model.LifecycleId, Process = PublishProcessChange.Create, Plan = _ctx.Plan };
    }

    private async Task<PlanApplicationPreview> PreviewExistingProjectAsync(CancellationToken ct)
    {
        var rebuilds = !_ctx.Application.KeepSteps && NeedsRebuild(DeploymentPlanFingerprint.Of(_ctx.Plan)) && !await ReleaseOfThisVersionExistsAsync(ct).ConfigureAwait(false);

        if (rebuilds) EnsureStepsMayBeReplaced();

        return new PlanApplicationPreview
        {
            ProjectId = _ctx.Project.Id,
            ProjectName = _ctx.Project.Name,
            ProjectLastModified = _ctx.Project.LastModifiedDate,
            ChannelId = _ctx.ChannelId,
            Process = rebuilds ? PublishProcessChange.Rebuild : PublishProcessChange.Keep,
            Plan = _ctx.Plan,
            ExistingSteps = ExistingSteps(),
            InputsChanged = await InputsChangeAsync(ct).ConfigureAwait(false)
        };
    }

    private List<ExistingProcessStep> ExistingSteps()
    {
        var owned = _ctx.OwnedSteps.Select(s => s.Id).ToHashSet();

        return _ctx.AllSteps.OrderBy(s => s.StepOrder).Select(s => new ExistingProcessStep { Id = s.Id, Order = s.StepOrder, Owned = owned.Contains(s.Id), TargetRoles = RolesOf(s.Id) }).ToList();
    }

    private List<string> RolesOf(int stepId) => _ctx.StepProperties.Where(p => p.StepId == stepId && p.PropertyName == SpecialVariables.Step.TargetRoles).SelectMany(p => (p.PropertyValue ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();

    // As ApplyInputsAsync would find it: a value that differs from the one stored for the environment is written.
    private async Task<bool> InputsChangeAsync(CancellationToken ct)
    {
        foreach (var (name, value) in _ctx.Application.InputValues)
        {
            var stored = await publishedProjects.FindEnvironmentVariableValueAsync(_ctx.Project.VariableSetId, PlanInputVariables.Name(name), _ctx.Application.EnvironmentId, ct).ConfigureAwait(false);

            if ((stored ?? string.Empty) != (value ?? string.Empty)) return true;
        }

        return false;
    }

    private async Task LoadExistingProjectAsync(CancellationToken ct)
    {
        _ctx.Project = await publishedProjects.FindByPackageAsync(_ctx.Application.SpaceId, _ctx.Application.PackageId, ct).ConfigureAwait(false);

        // Whoever publishes a new version was not asked whether they may make a project, so one that is gone by now is not made again.
        if (_ctx.Application.ProjectId is { } projectId && _ctx.Project?.Id != projectId)
            throw new DeploymentEntityNotFoundException("App", projectId);
    }

    // The package's project is only found here, by its marker: the caller must be allowed on it (in the target environment) before anything is written.
    private async Task EnsureExistingProjectInScopeAsync(CancellationToken ct)
    {
        if (_ctx.Project == null) return;

        await scopeGuard.EnsureAsync(_ctx.Project.SpaceId, [new ResourceScopeTarget(_ctx.Project.Id, _ctx.Project.ProjectGroupId, _ctx.Application.EnvironmentId)], ct).ConfigureAwait(false);
    }

    private async Task EnsureProjectAsync(CancellationToken ct)
    {
        if (_ctx.Project != null) return;

        var name = NewProjectName();

        await EnsureProjectNameFreeAsync(name, ct).ConfigureAwait(false);

        var model = await BuildProjectModelAsync(name, ct).ConfigureAwait(false);
        var created = await projects.CreatePublishedProjectAsync(new CreateProjectCommand { Project = model }, ct).ConfigureAwait(false);

        _ctx.Project = await projectData.GetProjectByIdAsync(created.Data.Id, ct).ConfigureAwait(false);
        _ctx.ProjectCreated = true;
    }

    private string NewProjectName() => string.IsNullOrWhiteSpace(_ctx.Application.ProjectName) ? _ctx.Application.PackageId : _ctx.Application.ProjectName.Trim();

    private async Task EnsureProjectNameFreeAsync(string name, CancellationToken ct)
    {
        if (await publishedProjects.ProjectNameExistsAsync(_ctx.Application.SpaceId, name, ct).ConfigureAwait(false))
            throw new PublishProjectNameConflictException(name);
    }

    private async Task<CreateOrUpdateProjectModel> BuildProjectModelAsync(string name, CancellationToken ct)
    {
        var spaceId = _ctx.Application.SpaceId;

        var groupId = _ctx.Application.ProjectGroupId ?? await publishedProjects.FirstProjectGroupIdAsync(spaceId, ct).ConfigureAwait(false) ?? throw new PublishDefaultsMissingException("project group", spaceId);

        await scopeGuard.EnsureAsync([new ResourceScopeTarget(ProjectGroupId: groupId, EnvironmentId: _ctx.Application.EnvironmentId)], ct).ConfigureAwait(false);
        var lifecycleId = _ctx.Application.LifecycleId ?? await publishedProjects.FirstLifecycleIdAsync(spaceId, _ctx.Application.EnvironmentId, ct).ConfigureAwait(false) ?? throw new PublishDefaultsMissingException($"lifecycle that lists environment {_ctx.Application.EnvironmentId}", spaceId);

        // The hash is empty until the process is built, so a run that stops half way is rebuilt by the next one.
        return new CreateOrUpdateProjectModel { Name = name, SpaceId = spaceId, ProjectGroupId = groupId, LifecycleId = lifecycleId, Json = Marker(string.Empty).ToJson() };
    }

    // Only the steps carrying OwnedStepProperty are publishing's; every other step is a person's and is never deleted.
    private async Task LoadOwnedStepsAsync(CancellationToken ct)
    {
        var existing = await stepData.GetDeploymentStepsByProcessIdAsync(_ctx.Project.DeploymentProcessId, ct).ConfigureAwait(false) ?? [];
        var properties = await stepProperties.GetDeploymentStepPropertiesByStepIdsAsync(existing.Select(s => s.Id).ToList(), ct).ConfigureAwait(false) ?? [];
        var marked = properties.Where(p => p.PropertyName == PublishedProjectMarker.OwnedStepProperty).Select(p => p.StepId).ToHashSet();

        _ctx.StepProperties = properties;
        _ctx.AllSteps = existing;
        _ctx.OwnedSteps = existing.Where(s => marked.Contains(s.Id)).ToList();
        _ctx.KeptStepCount = existing.Count - _ctx.OwnedSteps.Count;
    }

    // The process is shared by every environment, so its roles are too: publishing for one environment must not retarget the others. Roles the steps already target
    // are kept (asking for some of them is fine, machines match any role of a step); asking for a role no step targets is refused.
    private void KeepTheRolesOtherEnvironmentsUse()
    {
        var existing = ExistingRoles();

        if (existing.Count == 0) return;

        var requested = _ctx.Application.Plan.Steps.SelectMany(s => s.TargetRoles).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (requested.Any(r => !existing.Contains(r, StringComparer.OrdinalIgnoreCase)))
            throw new PublishTargetRolesConflictException(existing, requested);

        _ctx.Plan = _ctx.Application.Plan.WithRoles(existing);
    }

    private List<string> ExistingRoles()
    {
        var ownedIds = _ctx.OwnedSteps.Select(s => s.Id).ToHashSet();
        var values = _ctx.StepProperties.Where(p => ownedIds.Contains(p.StepId) && p.PropertyName == SpecialVariables.Step.TargetRoles).Select(p => p.PropertyValue);

        return values.SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task SyncProcessAsync(CancellationToken ct)
    {
        var hash = DeploymentPlanFingerprint.Of(_ctx.Plan);

        var staysAsItIs = !NeedsRebuild(hash) && !_ctx.Application.KeepSteps;

        if (staysAsItIs && !RuntimeIsNew()) return;
        if (await ReleaseOfThisVersionExistsAsync(ct).ConfigureAwait(false)) return;

        if (staysAsItIs)
        {
            await RecordMarkerAsync(PublishedProjectMarker.TryParse(_ctx.Project.Json) with { Runtime = _ctx.Application.Runtime }, ct).ConfigureAwait(false);
            return;
        }

        if (_ctx.Application.KeepSteps)
        {
            await RecordThatStepsStayAsync(ct).ConfigureAwait(false);
            return;
        }

        EnsureStepsMayBeReplaced();
        await DeleteOwnedStepsAsync(ct).ConfigureAwait(false);
        await CreateStepsAsync(ct).ConfigureAwait(false);
        await RecordMarkerAsync(Marker(hash), ct).ConfigureAwait(false);

        _ctx.ProcessUpdated = !_ctx.ProjectCreated;
    }

    private async Task RecordThatStepsStayAsync(CancellationToken ct)
    {
        var marker = PublishedProjectMarker.TryParse(_ctx.Project.Json);

        var kept = marker with { KeepsSteps = true, DockerfileSha256 = _ctx.Application.DockerfileSha256 };

        if (marker != kept) await RecordMarkerAsync(kept, ct).ConfigureAwait(false);
    }

    // An app published before this was kept has the same steps as before, so nothing else would write it down.
    private bool RuntimeIsNew() => _ctx.Application.Runtime is { } runtime && runtime != PublishedProjectMarker.TryParse(_ctx.Project.Json)?.Runtime;

    private void EnsureStepsMayBeReplaced()
    {
        if (_ctx.Application.ChangedSteps is { } changed) throw new StepsChangedByHandException(changed);
    }

    private bool NeedsRebuild(string hash)
    {
        var marker = PublishedProjectMarker.TryParse(_ctx.Project.Json);

        return _ctx.Application.RebuildSteps || marker?.PlanHash != hash || !string.Equals(marker.Recipe, _ctx.Application.RecipeKind, StringComparison.Ordinal) || !PartsOfApp.AreSame(marker.Parts, _ctx.Application.Parts) || marker.DockerfileSha256 != _ctx.Application.DockerfileSha256;
    }

    // Publishing a version that has a release is promoting that release: it deploys with the process snapshot it was made with, so rebuilding the process now only
    // changes what the next new version will use, and would drag an older version's plan over a newer one's.
    private async Task<bool> ReleaseOfThisVersionExistsAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_ctx.Application.PackageVersion)) return false;

        return await releaseData.GetReleaseByVersionAsync(_ctx.Project.Id, _ctx.ChannelId, _ctx.Application.PackageVersion, ct).ConfigureAwait(false) != null;
    }

    private async Task DeleteOwnedStepsAsync(CancellationToken ct)
    {
        if (_ctx.OwnedSteps.Count == 0) return;

        _ctx.FirstOwnedOrder = _ctx.OwnedSteps.Min(s => s.StepOrder);

        await stepData.DeleteDeploymentStepsAsync(_ctx.OwnedSteps, cancellationToken: ct).ConfigureAwait(false);
    }

    // The rebuilt steps take the place of the first replaced one, so the steps a person added keep their places around them.
    private async Task CreateStepsAsync(CancellationToken ct)
    {
        for (var i = 0; i < _ctx.Plan.Steps.Count; i++)
            await CreateStepAsync(_ctx.Plan.Steps[i], i, ct).ConfigureAwait(false);
    }

    private async Task CreateStepAsync(PlanStep step, int index, CancellationToken ct)
    {
        var command = new CreateDeploymentStepCommand { SpaceId = _ctx.Application.SpaceId, ProcessId = _ctx.Project.DeploymentProcessId, Step = ToStepModel(step) };

        if (_ctx.KeptStepCount == 0 || _ctx.FirstOwnedOrder == null)
            await steps.CreateDeploymentStepAsync(command, ct).ConfigureAwait(false);
        else
            await steps.InsertDeploymentStepAsync(command, _ctx.FirstOwnedOrder.Value + index, ct).ConfigureAwait(false);
    }

    private async Task RecordMarkerAsync(PublishedProjectMarker marker, CancellationToken ct)
    {
        _ctx.Project.Json = marker.ToJson(_ctx.Project.Json);

        await projectData.UpdateProjectAsync(_ctx.Project, cancellationToken: ct).ConfigureAwait(false);
    }

    // The values the recipe asked for are project variables scoped to this environment, so one shared process serves every environment with its own.
    private async Task ApplyInputsAsync(CancellationToken ct)
    {
        foreach (var (name, value) in _ctx.Application.InputValues)
            _ctx.InputsChanged |= await publishedProjects.UpsertEnvironmentVariableAsync(_ctx.Project.VariableSetId, PlanInputVariables.Name(name), _ctx.Application.EnvironmentId, value, ct).ConfigureAwait(false);
    }

    private async Task ResolveChannelAsync(CancellationToken ct)
    {
        var channel = await channels.GetDefaultChannelByProjectIdAsync(_ctx.Project.Id, ct).ConfigureAwait(false);

        _ctx.ChannelId = channel?.Id ?? throw new DeploymentEntityNotFoundException("Default channel of project", _ctx.Project.Id);
    }

    // A release finds the version of a step's package by the name the action has, and a person may have given steps that were not rebuilt another one.
    private async Task FindPackageActionsAsync(CancellationToken ct)
    {
        _ctx.PackageActionNames = _ctx.Plan.Steps.SelectMany(s => s.Actions).Where(a => a.Package != null).Select(a => a.Name).ToList();

        if (_ctx.ProjectCreated || _ctx.ProcessUpdated || _ctx.PackageActionNames.Count == 0) return;

        var stored = await publishedProjects.OwnedPackageActionNamesAsync(_ctx.Project.DeploymentProcessId, _ctx.Application.PackageId, ct).ConfigureAwait(false);

        if (stored is { Count: > 0 }) _ctx.PackageActionNames = stored;
    }

    private AppliedPlan BuildResult()
    {
        return new AppliedPlan { ProjectId = _ctx.Project.Id, ChannelId = _ctx.ChannelId, VariableSetId = _ctx.Project.VariableSetId, ProjectCreated = _ctx.ProjectCreated, ProcessUpdated = _ctx.ProcessUpdated, InputsChanged = _ctx.InputsChanged, PackageActionNames = _ctx.PackageActionNames };
    }

    private PublishedProjectMarker Marker(string hash) => new(_ctx.Application.PackageId, _ctx.Application.RecipeKind, hash) { StepsHash = hash.Length == 0 ? null : DeploymentPlanFingerprint.WithoutRoles(_ctx.Plan), Parts = _ctx.Application.Parts, DockerfileSha256 = _ctx.Application.DockerfileSha256, Runtime = _ctx.Application.Runtime };

    private CreateOrUpdateDeploymentStepModel ToStepModel(PlanStep step)
    {
        var roles = new StepPropertyModel { PropertyName = SpecialVariables.Step.TargetRoles, PropertyValue = string.Join(',', step.TargetRoles) };
        var owned = new StepPropertyModel { PropertyName = PublishedProjectMarker.OwnedStepProperty, PropertyValue = "true" };

        return new CreateOrUpdateDeploymentStepModel
        {
            Name = step.Name,
            StepType = MadeStep.Type,
            Condition = MadeStep.Condition,
            StartTrigger = MadeStep.StartTrigger,
            PackageRequirement = MadeStep.PackageRequirement,
            IsRequired = true,
            Properties = [roles, owned],
            Actions = step.Actions.Select(ToActionModel).ToList()
        };
    }

    private CreateOrUpdateDeploymentActionModel ToActionModel(PlanAction action)
    {
        var properties = action.Properties.Select(p => new ActionPropertyModel { PropertyName = p.Key, PropertyValue = p.Value }).ToList();

        if (action.Package != null) properties.AddRange(PackageProperties(action.Package));

        return new CreateOrUpdateDeploymentActionModel { Name = action.Name, ActionType = action.ActionType, IsRequired = true, Properties = properties };
    }

    private IEnumerable<ActionPropertyModel> PackageProperties(PlanPackageReference package)
    {
        yield return new ActionPropertyModel { PropertyName = SpecialVariables.Action.PackageFeedId, PropertyValue = _ctx.Application.FeedId.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        yield return new ActionPropertyModel { PropertyName = SpecialVariables.Action.PackageId, PropertyValue = package.PackageId };
    }

    private sealed class ApplierContext
    {
        // Input
        public PlanApplication Application { get; set; }
        public DeploymentPlan Plan { get; set; }

        // Process
        public List<DeploymentStep> AllSteps { get; set; } = new();
        public List<DeploymentStep> OwnedSteps { get; set; } = new();
        public List<DeploymentStepProperty> StepProperties { get; set; } = new();
        public int KeptStepCount { get; set; }
        public int? FirstOwnedOrder { get; set; }
        public List<string> PackageActionNames { get; set; } = new();

        // Project
        public ProjectEntity Project { get; set; }
        public bool ProjectCreated { get; set; }
        public bool ProcessUpdated { get; set; }
        public bool InputsChanged { get; set; }
        public int ChannelId { get; set; }
    }
}
