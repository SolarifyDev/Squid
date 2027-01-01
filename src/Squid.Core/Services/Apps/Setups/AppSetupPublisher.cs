using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Apps.Sources;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.Identity.Acting;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Parts;
using Squid.Core.Settings.Apps;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupPublisher : IScopedDependency
{
    /// <summary>
    /// Publishes what the run holds, once, as whoever started it, and leaves the run waiting for the deployment. May be called again after any interruption: a deployment the run already made is found and followed, never
    /// made a second time. Answers how the run ends when nothing is published, null otherwise; throws what publishing throws.
    /// </summary>
    Task<AppSetupOutcome> PublishAsync(AppSetupState state, int claim, CancellationToken ct);
}

public sealed class AppSetupPublisher(IAppSetupStore store, IAppSetupDataProvider data, IPublishedProjectDataProvider projects, IServerTaskDataProvider tasks, IActingPersonRunner people, IAppSetupVariables variables, IAppSetupRepairer repairer, IAppSourceService appSources, ISquidBackgroundJobClient jobs, AppSetupSetting setting) : IAppSetupPublisher
{
    private const int MaxNames = 5;

    public async Task<AppSetupOutcome> PublishAsync(AppSetupState state, int claim, CancellationToken ct)
    {
        var run = state.Run;
        var projectId = run.ProjectId ?? await FindOwnProjectAsync(run, ct).ConfigureAwait(false);
        var newer = projectId == null ? [] : await data.GetDeploymentsAfterAsync(projectId.Value, run.SeenDeploymentId, ct).ConfigureAwait(false);

        if (newer.FirstOrDefault(d => IsOwn(d, run)) is { } own) return await FollowAsync(state, claim, projectId.Value, own, ct).ConfigureAwait(false);

        if (newer.Count > 0) return AppSetupOutcome.Failed(AppSetupResultCodes.Superseded, newer[^1].Version);
        if (run.CreatedDate < DateTimeOffset.UtcNow - setting.PublishWithin) return AppSetupOutcome.Failed(AppSetupResultCodes.Expired);

        // The last thing before publishing: it fails when the run was cancelled, is another server's by now, or may not publish again. Only a run that published before has a reason, and ends with it.
        if (!await store.BeginPublishAsync(run.Id, claim, ct).ConfigureAwait(false)) return run.ResultCode == null ? null : AppSetupOutcome.Failed(run.ResultCode, run.ResultDetail);

        run.Step = AppSetupStep.Publish;

        var (isHeld, stored) = await store.ReadVariablesAsync(run.Id, claim, ct).ConfigureAwait(false);

        if (!isHeld) return null;

        var command = BuildCommand(run, projectId, variables.Read(stored, run.SpaceId));

        try
        {
            if (await SendAsync(run, claim, command, ct).ConfigureAwait(false) is not { } published) return null;

            await WaitAsync(state, claim, new AppSetupDeployment(published.ProjectId, published.DeploymentId, published.TaskId), ct).ConfigureAwait(false);
        }
        catch (AppPublishedMeanwhileException) when (projectId != null)
        {
            if (await FindOwnDeploymentAsync(run, projectId.Value, ct).ConfigureAwait(false) is not { } late) throw;

            return await FollowAsync(state, claim, projectId.Value, late, ct).ConfigureAwait(false);
        }

        return null;
    }

    // What was published as this version stays as it is. When that leaves out what was asked for, the same files are published as a version of their own. Nothing was kept of the first try, and the copy has no release yet, so
    // it is made once. Null when the run is no longer this server's.
    private async Task<PublishAppResponseData> SendAsync(AppSetupRun run, int claim, PublishAppCommand command, CancellationToken ct)
    {
        try
        {
            return await PublishAsPersonAsync(run, command, ct).ConfigureAwait(false);
        }
        catch (ReleaseWithoutSettingsException without) when (command.ProjectId != null && run.CopiedFrom == null)
        {
            Log.Information("App setup: run {RunId} publishes the files of version {Version} again, whose release is without its {Missing}", run.Id, run.Version, without.Missing);
        }

        if (await CopyVersionAsync(run, claim, command.ProjectId.Value, ct).ConfigureAwait(false) is not { } copy) return null;

        (run.CopiedFrom, run.Version, command.Version) = (run.Version, copy, copy);

        return await PublishAsPersonAsync(run, command, ct).ConfigureAwait(false);
    }

    private async Task<PublishAppResponseData> PublishAsPersonAsync(AppSetupRun run, PublishAppCommand command, CancellationToken ct) =>
        (await people.RunAsync(PersonOf(run), (mediator, token) => mediator.SendAsync<PublishAppCommand, PublishAppResponse>(command, token), ct).ConfigureAwait(false)).Data;

    // Somebody who takes the name at the same moment gets it, and the copy the next one.
    private async Task<string> CopyVersionAsync(AppSetupRun run, int claim, int projectId, CancellationToken ct)
    {
        var command = new CopyAppVersionCommand { SpaceId = run.SpaceId, ProjectId = projectId, Version = run.Version, PackageSha256 = run.PackageSha256, RunId = run.Id, Claim = claim };

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return (await people.RunAsync(PersonOf(run), (mediator, token) => mediator.SendAsync<CopyAppVersionCommand, CopyAppVersionResponse>(command, token), ct).ConfigureAwait(false)).Data.Version;
            }
            catch (PackageVersionAlreadyExistsException) when (attempt < MaxNames)
            {
            }
        }
    }

    // Another server that lost the run may have been about to store its deployment.
    private async Task<AppSetupRival> FindOwnDeploymentAsync(AppSetupRun run, int projectId, CancellationToken ct) =>
        (await data.GetDeploymentsAfterAsync(projectId, run.SeenDeploymentId, ct).ConfigureAwait(false)).FirstOrDefault(d => IsOwn(d, run));

    // The history first: interrupted in between, the deployment is found again and it is written again. It never names a change that no deployment has.
    private async Task WaitAsync(AppSetupState state, int claim, AppSetupDeployment deployment, CancellationToken ct)
    {
        await repairer.KeepTraceAsync(state, deployment.ProjectId, ct).ConfigureAwait(false);

        var change = await store.WaitForDeploymentAsync(state.Run.Id, claim, deployment with { Place = AppSourcePlace.Of(AppSetupSources.Read(state.Run.Source)?.Address) }, ct).ConfigureAwait(false);

        // Not on the holder's token, which may end now that nobody holds the run.
        await appSources.KeepTraceAsync(state.Run.SpaceId, deployment.ProjectId, change, state.Run.UserId, CancellationToken.None).ConfigureAwait(false);
    }

    // A new app this run was making when it was interrupted: made after the run was started, by the same person. Any other one is left to publishing, which refuses a package that is an app already.
    private async Task<int?> FindOwnProjectAsync(AppSetupRun run, CancellationToken ct)
    {
        var project = await projects.FindByPackageAsync(run.SpaceId, run.PackageId, ct).ConfigureAwait(false);

        return IsOwn(project, run) ? project.Id : null;
    }

    private static bool IsOwn(ProjectEntity project, AppSetupRun run) => project != null && project.Id > run.SeenProjectId && project.CreatedBy == run.UserId;

    // The same version by the same person since they started the run. Were it made by hand on another page, following it is still right: it is what they asked for.
    private static bool IsOwn(AppSetupRival deployment, AppSetupRun run) => deployment.TaskId != null && deployment.DeployedBy == run.UserId && string.Equals(deployment.Version, run.Version, StringComparison.OrdinalIgnoreCase);

    private async Task<AppSetupOutcome> FollowAsync(AppSetupState state, int claim, int projectId, AppSetupRival own, CancellationToken ct)
    {
        await EnsureStartedAsync(own.TaskId.Value, ct).ConfigureAwait(false);

        // Published by hand meanwhile, without what Squid was about to change: that change is nobody's, so the run neither claims it nor goes on.
        if (!await repairer.HasChangeAsync(state, projectId, own.EnvironmentId, ct).ConfigureAwait(false)) return AppSetupOutcome.Failed(AppSetupResultCodes.Superseded, own.Version);

        // One that was begun needs no second leave to be followed.
        if (state.Run.Step == AppSetupStep.Publish || await store.BeginPublishAsync(state.Run.Id, claim, ct).ConfigureAwait(false))
            await WaitAsync(state, claim, new AppSetupDeployment(projectId, own.DeploymentId, own.TaskId.Value), ct).ConfigureAwait(false);

        return null;
    }

    // Squid stopped after it stored the deployment and before it queued it: nothing else would ever start it. One planned for later still starts then.
    // Queueing one that is queued already does no harm, only the first job to come gets the task.
    private async Task EnsureStartedAsync(int taskId, CancellationToken ct)
    {
        var task = await tasks.GetServerTaskByIdNoTrackingAsync(taskId, ct).ConfigureAwait(false);

        if (task?.State != TaskState.Pending || !string.IsNullOrEmpty(task.JobId)) return;

        var jobId = task.QueueTime > DateTimeOffset.UtcNow
            ? jobs.Schedule<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None), task.QueueTime)
            : jobs.Enqueue<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None));

        await tasks.SetJobIdAsync(taskId, jobId, ct).ConfigureAwait(false);
    }

    // Starting the run was refused unless a person said that the steps may be replaced.
    private static ActingPerson PersonOf(AppSetupRun run) => new(run.UserId, run.SpaceId, run.ApiKeyId, run.SignInVersion, run.Steps == PublishStepsAnswers.Replace);

    private static PublishAppCommand BuildCommand(AppSetupRun run, int? projectId, List<AppVariableModel> variables) => new()
    {
        SpaceId = run.SpaceId,
        ProjectId = projectId,
        Name = run.Name,
        MachineId = run.MachineId,
        PackageId = run.PackageId,
        Version = run.Version,
        ContainerPort = run.ContainerPort,
        HealthPath = run.HealthPath,
        Variables = variables,
        Parts = PartsJson.TryRead(run.Parts),
        WithoutPackageScripts = run.WithoutPackageScripts,
        Steps = run.Steps,
        StepsSha256 = run.StepsSha256,
        PackageSha256 = run.PackageSha256,
        SeenDeploymentId = run.SeenDeploymentId
    };
}
