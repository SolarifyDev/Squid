using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.TargetAutoDeploy;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Release;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

/// <summary>Loads the Deployment, Release, Project, Environment, Channel, and SelectedPackages entities.</summary>
public sealed class LoadDeploymentDataPhase(
    IDeploymentDataProvider deploymentDataProvider,
    IReleaseDataProvider releaseDataProvider,
    IProjectDataProvider projectDataProvider,
    IEnvironmentDataProvider environmentDataProvider,
    IChannelDataProvider channelDataProvider,
    IReleaseSelectedPackageDataProvider releaseSelectedPackageDataProvider,
    ITargetAutoDeployExecutionPolicy targetAutoDeployPolicy) : IDeploymentPipelinePhase
{
    public int Order => 200;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        Log.Information("[Deploy] Loading deployment data for task {TaskId}", ctx.ServerTaskId);

        var deployment = await deploymentDataProvider.GetDeploymentByTaskIdAsync(ctx.ServerTaskId, ct).ConfigureAwait(false);

        if (deployment == null) throw new DeploymentEntityNotFoundException("Deployment", $"taskId:{ctx.ServerTaskId}");

        ctx.Deployment = deployment;
        ctx.Deployment.DeploymentRequestPayload = DeploymentTargetFinder.ParseRequestPayload(deployment.Json);

        if (ctx.Task.IsTriggerTask)
            ctx.TargetAutoDeployScope = await targetAutoDeployPolicy.ResolveAsync(ctx.Task, deployment, ct).ConfigureAwait(false);

        var release = await releaseDataProvider.GetReleaseByIdAsync(deployment.ReleaseId, ct).ConfigureAwait(false);

        if (release == null) throw new DeploymentEntityNotFoundException("Release", $"id:{deployment.ReleaseId}");

        ctx.Release = release;

        var project = await projectDataProvider.GetProjectByIdAsync(deployment.ProjectId, ct).ConfigureAwait(false);
        var environment = await environmentDataProvider.GetEnvironmentByIdAsync(deployment.EnvironmentId, ct).ConfigureAwait(false);
        var channel = await channelDataProvider.GetChannelByIdAsync(deployment.ChannelId, ct).ConfigureAwait(false);

        ctx.Project = project;
        ctx.Environment = environment;
        ctx.Channel = channel;
        await LoadSelectedPackagesAsync(ctx, ct).ConfigureAwait(false);
        ctx.UseGuidedFailure = (ctx.Deployment.DeploymentRequestPayload?.UseGuidedFailure ?? false) || (environment?.UseGuidedFailure ?? false);
    }

    private async Task LoadSelectedPackagesAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        ctx.SelectedPackages = await releaseSelectedPackageDataProvider.GetByReleaseIdAsync(ctx.Release.Id, ct).ConfigureAwait(false);
    }
}
