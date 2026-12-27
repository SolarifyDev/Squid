using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupVerifier : IScopedDependency
{
    /// <summary>How the run ends, by its deployment; null when that is not over, and the run waits again.</summary>
    Task<AppSetupOutcome> VerifyAsync(AppSetupState state, int claim, CancellationToken ct);
}

/// <summary>Only reads what the deployment came to, so it needs no person: a deployment that runs is an ordinary one, whoever loses their access meanwhile.</summary>
public sealed class AppSetupVerifier(IAppSetupStore store, IAppSetupDataProvider data, IServerTaskDataProvider tasks) : IAppSetupVerifier
{
    public async Task<AppSetupOutcome> VerifyAsync(AppSetupState state, int claim, CancellationToken ct)
    {
        var projectId = state.Run.ProjectId.GetValueOrDefault();
        var task = await tasks.GetServerTaskByIdNoTrackingAsync(state.Attempt.TaskId.GetValueOrDefault(), ct).ConfigureAwait(false);

        if (task == null || !await data.AppExistsAsync(state.Run.SpaceId, projectId, ct).ConfigureAwait(false)) return AppSetupOutcome.Failed(AppSetupResultCodes.AppDeleted);

        if (task.State == TaskState.Success) return new AppSetupOutcome(AppSetupStatus.Succeeded);
        if (task.State == TaskState.Cancelled) return new AppSetupOutcome(AppSetupStatus.Cancelled);
        if (TaskState.IsTerminal(task.State)) return OfFailure(PublishOutcomeJson.Read(task.JSON).FirstOrDefault(o => o.FailureCode != null));

        await store.WaitForDeploymentAsync(state.Run.Id, claim, new AppSetupDeployment(projectId, state.Attempt.DeploymentId.GetValueOrDefault(), task.Id), ct).ConfigureAwait(false);

        return null;
    }

    private static AppSetupOutcome OfFailure(PublishOutcome failure) => AppSetupOutcome.Failed(failure?.FailureCode ?? PublishFailureCodes.Unknown, failure?.FailureDetail);
}
