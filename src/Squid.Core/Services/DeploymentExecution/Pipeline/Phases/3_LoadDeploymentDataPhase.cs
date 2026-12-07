using System.Text.Json;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

public sealed class LoadDeploymentDataPhase(
    IDeploymentDataProvider deploymentDataProvider,
    IReleaseDataProvider releaseDataProvider,
    IProjectDataProvider projectDataProvider,
    IEnvironmentDataProvider environmentDataProvider,
    IChannelDataProvider channelDataProvider,
    IReleaseSelectedPackageDataProvider releaseSelectedPackageDataProvider,
    IRepository repository = null,
    ITriggerDeploymentHistory triggerHistory = null) : IDeploymentPipelinePhase
{
    public int Order => 200;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        await LoadDeploymentAsync(ctx, ct).ConfigureAwait(false);
        await LoadSelectedPackagesAsync(ctx, ct).ConfigureAwait(false);
    }

    private async Task LoadDeploymentAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        var deployment = await deploymentDataProvider.GetDeploymentByTaskIdAsync(ctx.Task.Id, ct).ConfigureAwait(false);

        if (deployment == null) throw new DeploymentEntityNotFoundException("Deployment", $"task:{ctx.Task.Id}");

        ctx.Deployment = deployment;
        ctx.Deployment.DeploymentRequestPayload = DeploymentTargetFinder.ParseRequestPayload(deployment.Json);

        if (ctx.Task.IsTriggerTask)
            await LoadTargetAutoDeployAsync(ctx, ct).ConfigureAwait(false);

        var release = await releaseDataProvider.GetReleaseByIdAsync(deployment.ReleaseId, ct).ConfigureAwait(false);

        if (release == null) throw new DeploymentEntityNotFoundException("Release", $"id:{deployment.ReleaseId}");

        var project = await projectDataProvider.GetProjectByIdAsync(deployment.ProjectId, ct).ConfigureAwait(false);
        var environment = await environmentDataProvider.GetEnvironmentByIdAsync(deployment.EnvironmentId, ct).ConfigureAwait(false);
        var channel = await channelDataProvider.GetChannelByIdAsync(deployment.ChannelId, ct).ConfigureAwait(false);

        ctx.Release = release;
        ctx.Project = project;
        ctx.Environment = environment;
        ctx.Channel = channel;
        ctx.UseGuidedFailure = (ctx.Deployment.DeploymentRequestPayload?.UseGuidedFailure ?? false) || (environment?.UseGuidedFailure ?? false);
    }

    private async Task LoadTargetAutoDeployAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        var deployment = ctx.Deployment;
        var run = repository == null ? null : await repository.QueryNoTracking<ProjectTriggerRun>(
                r => r.DeploymentId == deployment.Id && r.ActionType == ProjectTriggerActions.AutoDeploy)
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);

        if (run == null && deployment.MachineId == 0) return;

        var payload = deployment.DeploymentRequestPayload;
        var plan = run?.ActionPlanJson == null ? null : JsonSerializer.Deserialize<TriggerActionPlan>(run.ActionPlanJson);

        if (run?.TaskId != ctx.Task.Id || run.TriggerType != ProjectTriggerTypes.DeploymentTarget
            || plan?.MachineAvailabilityEventId is not > 0 || plan.BaselineDeploymentId is not > 0
            || deployment.MachineId <= 0 || plan.SpecificMachineIds is not [> 0]
            || payload.SpecificMachineIds is not [> 0] || payload.ExcludedMachineIds is { Count: > 0 }
            || plan.SpecificMachineIds[0] != deployment.MachineId || payload.SpecificMachineIds[0] != deployment.MachineId
            || plan.ReleaseId != deployment.ReleaseId || payload.ReleaseId != deployment.ReleaseId
            || plan.EnvironmentId != deployment.EnvironmentId || payload.EnvironmentId != deployment.EnvironmentId
            || plan.ChannelId != deployment.ChannelId || deployment.ProcessSnapshotId is not > 0
            || deployment.VariableSetSnapshotId is not > 0
            || !new HashSet<int>(plan.SkipActionIds ?? []).SetEquals(payload.SkipActionIds ?? [])
            || plan.UseGuidedFailure != payload.UseGuidedFailure)
            throw new DeploymentTargetException("The auto-deployment has no matching saved machine scope or baseline.", deployment.Id);

        var configuration = DeploymentTargetTriggerHandler.ReadConfiguration(run.ConfigurationJson);

        if (!DeploymentTargetTriggerHandler.MatchesEnvironment(configuration, deployment.EnvironmentId) || triggerHistory == null)
            throw new DeploymentTargetException("The saved environment is outside the auto-deployment scope.", deployment.Id);

        var currentBaseline = await triggerHistory.FindLatestSuccessfulAsync(
            deployment.SpaceId, deployment.ProjectId, deployment.EnvironmentId, ct: ct).ConfigureAwait(false);

        if (currentBaseline == null || currentBaseline.DeploymentId != plan.BaselineDeploymentId
            || currentBaseline.ProcessSnapshotId != deployment.ProcessSnapshotId
            || currentBaseline.VariableSetSnapshotId != deployment.VariableSetSnapshotId)
            throw new DeploymentTargetException("The environment deployment changed after this auto-deployment was queued.", deployment.Id);

        ctx.TargetAutoDeployConfiguration = configuration;
    }

    private async Task LoadSelectedPackagesAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        ctx.SelectedPackages = await releaseSelectedPackageDataProvider.GetByReleaseIdAsync(ctx.Release.Id, ct).ConfigureAwait(false);
    }
}
