using System.Globalization;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Actions;

public sealed class TriggerBusinessActions : ITriggerBusinessActions
{
    private readonly ITriggerActionDataProvider _dataProvider;
    private readonly IReleaseService _releases;
    private readonly IDeploymentService _deployments;
    private readonly IDeploymentSnapshotService _snapshots;
    private readonly TriggerReleasePackageResolver _packages;
    private readonly TriggerDeploymentHistory _history;

    public TriggerBusinessActions(
        ITriggerActionDataProvider dataProvider,
        IReleaseService releases,
        IDeploymentService deployments,
        IDeploymentSnapshotService snapshots,
        TriggerReleasePackageResolver packages,
        TriggerDeploymentHistory history)
    {
        _dataProvider = dataProvider;
        _releases = releases;
        _deployments = deployments;
        _snapshots = snapshots;
        _packages = packages;
        _history = history;
    }

    public async Task<TriggerActionResult> ExecuteAsync(
        ProjectTriggerDefinition definition, string actionType, TriggerActionPlan plan, CancellationToken ct)
    {
        ValidateExecution(definition, actionType, plan);

        var project = await _dataProvider.GetEnabledProjectAsync(definition.SpaceId, definition.ProjectId, ct)
            ?? throw new TriggerActionRejectedException("The trigger's Project is disabled or unavailable in this Space.");

        return await ExecuteActionAsync(project, definition, actionType, plan, ct);
    }

    private void ValidateExecution(ProjectTriggerDefinition definition, string actionType, TriggerActionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(plan);

        if (!_dataProvider.HasActiveTransaction)
            throw new InvalidOperationException("Trigger actions require the caller's business transaction.");

        if (definition.ActionType != actionType)
            throw new TriggerActionRejectedException("The requested action differs from the recorded trigger configuration.");
    }

    private async Task<TriggerActionResult> ExecuteActionAsync(
        Project project,
        ProjectTriggerDefinition definition,
        string actionType,
        TriggerActionPlan plan,
        CancellationToken ct)
    {
        switch (actionType)
        {
            case ProjectTriggerActions.CreateRelease:
                return await CreateReleaseAsync(project, definition, plan, ct).ConfigureAwait(false);
            case ProjectTriggerActions.DeployNewRelease:
                return await DeployNewReleaseAsync(project, definition, plan, ct).ConfigureAwait(false);
            case ProjectTriggerActions.AutoDeploy:
            case ProjectTriggerActions.DeployLatestRelease:
            case ProjectTriggerActions.DeployLatestReleaseToEnvironment:
                return await DeployExistingReleaseAsync(definition, plan, ct).ConfigureAwait(false);
            default:
                throw new TriggerActionRejectedException("This trigger business action is unsupported.");
        }
    }

    private async Task<TriggerActionResult> DeployNewReleaseAsync(
        Project project, ProjectTriggerDefinition definition, TriggerActionPlan plan, CancellationToken ct)
    {
        await ValidateTargetsAsync(definition, plan, ct).ConfigureAwait(false);

        var release = await CreateReleaseAsync(project, definition, plan, ct).ConfigureAwait(false);

        return await CreateDeploymentAsync(definition, plan, release.ReleaseId, ct).ConfigureAwait(false);
    }

    private async Task<TriggerActionResult> DeployExistingReleaseAsync(
        ProjectTriggerDefinition definition, TriggerActionPlan plan, CancellationToken ct)
    {
        await ValidateTargetsAsync(definition, plan, ct).ConfigureAwait(false);

        var baseline = await ValidateExistingReleaseAsync(definition, plan, ct).ConfigureAwait(false);

        return await CreateDeploymentAsync(definition, plan, plan.ReleaseId.Value, ct,
            definition.ActionType == ProjectTriggerActions.AutoDeploy ? baseline : null).ConfigureAwait(false);
    }

    private async Task<TriggerActionResult> CreateReleaseAsync(
        Project project, ProjectTriggerDefinition definition, TriggerActionPlan plan, CancellationToken ct)
    {
        if (plan.ChannelId is not > 0 || plan.ReleaseId != null || plan.BaselineDeploymentId != null)
            throw new TriggerActionRejectedException("A new release requires a concrete Channel and cannot reference an existing release or baseline.");

        var channelId = plan.ChannelId.Value;
        var externalFeed = definition.TriggerType == ProjectTriggerTypes.ExternalFeed;

        var references = await _packages.ValidateAsync(definition, plan, ct).ConfigureAwait(false);

        if (externalFeed && plan.ExternalFeedChanges is { Count: > 0 } changed)
        {
            foreach (var change in changed)
            {
                if (change == null || !plan.SelectedPackages.Any(selection => SamePackage(change, selection)))
                    throw new TriggerActionRejectedException("External feed changes must match the frozen package selections.");
            }

            var candidates = plan.SelectedPackages.OrderByDescending(selection => SamePackage(changed[0], selection)).ToList();

            // Serialise with other trigger executions on this Channel first: dedup must see a release another trigger just committed,
            // otherwise two triggers observing the same version both create a release. The allocation inside AllocateAsync re-enters
            // the same transaction-scoped lock.
            await _dataProvider.LockReleaseVersionAsync(channelId, ct).ConfigureAwait(false);

            // A release is reused only when every frozen selection matches it. Checking changes independently can match
            // different releases (A=1.1 from one, B=1.1 from another) and silently skip the combination.
            var matches = await _dataProvider.FindReleasesMatchingPackagesAsync(
                project.SpaceId, project.Id, channelId, candidates, ct).ConfigureAwait(false);

            // ReleaseSelectedPackage stores the container name. Only the process snapshot identifies the actual image.
            foreach (var match in matches.DistinctBy(m => m.SnapshotId))
            {
                var snapshot = await _snapshots.LoadProcessSnapshotAsync(match.SnapshotId, ct).ConfigureAwait(false);
                if (snapshot.OriginalProcessId == project.DeploymentProcessId
                    && TriggerPackageReferences.MatchesSnapshot(snapshot, channelId, references))
                    return new TriggerActionResult(match.ReleaseId) { ReleaseReused = true };
            }
        }

        var version = await TriggerReleaseVersion.AllocateAsync(
            _dataProvider, project, channelId, plan.Version, ct,
            useDefaultReleaseVersioning: TriggerReleaseVersion.ReadUseDefaultReleaseVersioning(definition.ConfigurationJson)).ConfigureAwait(false);

        var created = await _releases.CreateReleaseAsync(new CreateReleaseCommand
        {
            SpaceId = project.SpaceId,
            ProjectId = project.Id,
            ChannelId = channelId,
            Version = version,
            SelectedPackages = plan.SelectedPackages ?? []
        }, new ReleaseDraftOptions { UseFrozenPackageSelections = true }, ct)
            .ConfigureAwait(false);

        await ValidateCreatedSnapshotAsync(
            project, created.Release.ProjectDeploymentProcessSnapshotId, channelId, plan,
            externalFeed, ct).ConfigureAwait(false);

        return new TriggerActionResult(created.Release.Id);
    }

    private static bool SamePackage(CreateReleaseSelectedPackageDto left, CreateReleaseSelectedPackageDto right) =>
        left.FeedId == right.FeedId
        && string.Equals(left.ActionName, right.ActionName, StringComparison.Ordinal)
        && string.Equals(left.PackageReferenceName, right.PackageReferenceName, StringComparison.Ordinal)
        && string.Equals(left.Version, right.Version, StringComparison.Ordinal);

    private async Task ValidateCreatedSnapshotAsync(
        Project project, int snapshotId, int channelId, TriggerActionPlan plan, bool skipDynamicPackages, CancellationToken ct)
    {
        // ReleaseService takes the immutable snapshot. Abort the Run transaction if configuration changed.
        var snapshot = await _snapshots.LoadProcessSnapshotAsync(snapshotId, ct).ConfigureAwait(false);

        if (snapshot.OriginalProcessId != project.DeploymentProcessId)
            throw new TriggerActionRejectedException("The Project's deployment process changed during release creation.");

        TriggerPackageReferences.ValidateSnapshot(snapshot, channelId, plan.PackageReferenceFingerprint, skipDynamicPackages);
    }

    private async Task<SuccessfulTriggerDeployment> ValidateExistingReleaseAsync(
        ProjectTriggerDefinition definition, TriggerActionPlan plan, CancellationToken ct)
    {
        if (plan.ReleaseId is not > 0
            || (definition.ActionType == ProjectTriggerActions.DeployLatestReleaseToEnvironment
                && plan.ChannelId is not > 0))
            throw new TriggerActionRejectedException("The deployment requires a concrete release and its configured Channel.");

        var exists = await _dataProvider.ReleaseExistsAsync(
            definition.SpaceId, definition.ProjectId, plan.ReleaseId.Value, plan.ChannelId, ct).ConfigureAwait(false);

        if (!exists)
            throw new TriggerActionRejectedException("The frozen release or its Channel is unavailable in the trigger's Project and Space.");

        if (definition.TriggerType == ProjectTriggerTypes.Scheduled && definition.ActionType == ProjectTriggerActions.DeployLatestReleaseToEnvironment
            && !await _dataProvider.IsFirstPhaseEnvironmentAsync(definition.SpaceId, definition.ProjectId,
                plan.ChannelId.Value, plan.EnvironmentId.Value, ct).ConfigureAwait(false))
            throw new TriggerActionRejectedException("The destination is no longer in the first phase of the channel lifecycle.");

        if (definition.ActionType is not
            (ProjectTriggerActions.AutoDeploy or ProjectTriggerActions.DeployLatestRelease)) return null;

        var source = plan.SourceEnvironmentId ?? plan.EnvironmentId.Value;
        var baseline = await _history.FindSuccessfulAsync(
            definition.SpaceId,
            definition.ProjectId,
            source,
            plan.ChannelId,
            plan.BaselineDeploymentId,
            ct).ConfigureAwait(false);

        if (baseline == null || baseline.ReleaseId != plan.ReleaseId)
            throw new TriggerActionRejectedException("The selected release has no matching successful baseline deployment in the source environment.");

        return baseline;
    }

    private async Task ValidateTargetsAsync(
        ProjectTriggerDefinition definition, TriggerActionPlan plan, CancellationToken ct)
    {
        ValidateEnvironmentPlan(definition, plan);

        var environmentIds = new[] { plan.EnvironmentId.Value, plan.SourceEnvironmentId ?? plan.EnvironmentId.Value }
            .Distinct().ToArray();
        var count = await _dataProvider.CountEnvironmentsAsync(
            definition.SpaceId, environmentIds, ct).ConfigureAwait(false);

        if (count != environmentIds.Length)
            throw new TriggerActionRejectedException("An environment is unavailable in the trigger's Space.");

        await ValidateMachinesAsync(definition, plan, ct).ConfigureAwait(false);
    }

    private static void ValidateEnvironmentPlan(ProjectTriggerDefinition definition, TriggerActionPlan plan)
    {
        if (plan.EnvironmentId is not > 0
            || (definition.ActionType == ProjectTriggerActions.DeployLatestRelease
                && plan.SourceEnvironmentId is not > 0))
            throw new TriggerActionRejectedException("The deployment plan is missing a required environment.");

        if (definition.ActionType == ProjectTriggerActions.AutoDeploy
            && plan.SourceEnvironmentId.HasValue && plan.SourceEnvironmentId != plan.EnvironmentId)
            throw new TriggerActionRejectedException("A target catch-up requires its source and destination to be the same environment.");

        if (definition.ActionType == ProjectTriggerActions.DeployLatestReleaseToEnvironment
            && plan.BaselineDeploymentId.HasValue)
            throw new TriggerActionRejectedException("Deploying a Channel's selected release does not accept a baseline deployment.");
    }

    private async Task ValidateMachinesAsync(
        ProjectTriggerDefinition definition, TriggerActionPlan plan, CancellationToken ct)
    {
        var ids = plan.SpecificMachineIds?.Distinct().ToArray() ?? [];
        var catchup = definition.ActionType == ProjectTriggerActions.AutoDeploy;

        if (catchup && ids.Length != 1)
            throw new TriggerActionRejectedException("Auto-deploy requires exactly one target machine.");

        if (ids.Any(id => id <= 0))
            throw new TriggerActionRejectedException("A machine-scoped deployment requires a nonempty list of valid target machine IDs.");

        if (ids.Length == 0) return;

        var machines = await _dataProvider.GetEnabledMachinesAsync(definition.SpaceId, ids, ct).ConfigureAwait(false);

        if (machines.Count != ids.Length
            || machines.Any(m => !DeploymentTargetFinder.ParseIds(m.EnvironmentIds).Contains(plan.EnvironmentId.Value)
                                || (catchup && !DeploymentTargetTriggerHandler.IsDeployableHealthStatus(m.HealthStatus))))
            throw new TriggerActionRejectedException("A target machine is unavailable in the destination environment or no longer meets the required health state.");
    }

    private async Task<TriggerActionResult> CreateDeploymentAsync(
        ProjectTriggerDefinition definition, TriggerActionPlan plan, int releaseId, CancellationToken ct,
        SuccessfulTriggerDeployment targetBaseline = null)
    {
        var command = new CreateDeploymentCommand
        {
            SpaceId = definition.SpaceId,
            ReleaseId = releaseId,
            EnvironmentId = plan.EnvironmentId.Value,
            SpecificMachineIds = (plan.SpecificMachineIds ?? [])
                .Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList(),
            SkipActionIds = plan.SkipActionIds ?? [],
            UseGuidedFailure = plan.UseGuidedFailure
        };
        var result = targetBaseline == null
            ? await _deployments.CreateDeploymentForTriggerAsync(command, ct).ConfigureAwait(false)
            : await _deployments.CreateTargetAutoDeploymentAsync(command, targetBaseline, ct).ConfigureAwait(false);

        return new TriggerActionResult(releaseId, result.Deployment.Id, result.TaskId);
    }
}
