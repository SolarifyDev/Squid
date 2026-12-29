using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupVerifier : IScopedDependency
{
    /// <summary>How the run ends, by its deployment; null when that is not over and the run waits again, or when Squid repaired something and the run publishes once more.</summary>
    Task<AppSetupOutcome> VerifyAsync(AppSetupState state, int claim, CancellationToken ct);
}

/// <summary>Only reads what the deployment came to, so it needs no person: a deployment that runs is an ordinary one, whoever loses their access meanwhile.</summary>
public sealed class AppSetupVerifier(IAppSetupStore store, IAppSetupDataProvider data, IServerTaskDataProvider tasks, IAppSetupRepairer repairer) : IAppSetupVerifier
{
    public async Task<AppSetupOutcome> VerifyAsync(AppSetupState state, int claim, CancellationToken ct)
    {
        var projectId = state.Run.ProjectId.GetValueOrDefault();
        var task = await tasks.GetServerTaskByIdNoTrackingAsync(state.Attempt.TaskId.GetValueOrDefault(), ct).ConfigureAwait(false);

        if (task == null || !await data.AppExistsAsync(state.Run.SpaceId, projectId, ct).ConfigureAwait(false)) return AppSetupOutcome.Failed(AppSetupResultCodes.AppDeleted);

        if (task.State == TaskState.Success) return new AppSetupOutcome(AppSetupStatus.Succeeded);
        if (task.State == TaskState.Cancelled) return OfCancelled(task);
        if (TaskState.IsTerminal(task.State)) return await OfFailureAsync(state, claim, task, ct).ConfigureAwait(false);

        await store.WaitForDeploymentAsync(state.Run.Id, claim, new AppSetupDeployment(projectId, state.Attempt.DeploymentId.GetValueOrDefault(), task.Id), ct).ConfigureAwait(false);

        return null;
    }

    // Cancelled by a person, or by Squid because a newer publish went online while this one waited.
    private static AppSetupOutcome OfCancelled(ServerTaskEntity task)
    {
        var overtaken = PublishOutcomeJson.Read(task.JSON).FirstOrDefault(o => o.FailureCode == AppSetupResultCodes.Superseded);

        return overtaken == null ? new AppSetupOutcome(AppSetupStatus.Cancelled) : AppSetupOutcome.Failed(overtaken.FailureCode, overtaken.FailureDetail);
    }

    private async Task<AppSetupOutcome> OfFailureAsync(AppSetupState state, int claim, ServerTaskEntity task, CancellationToken ct)
    {
        var outcomes = PublishOutcomeJson.Read(task.JSON);

        if (task.State == TaskState.Failed && await repairer.RepairAsync(state, claim, outcomes, ct).ConfigureAwait(false)) return null;

        var failure = outcomes.FirstOrDefault(o => o.FailureCode != null);

        return AppSetupOutcome.Failed(failure?.FailureCode ?? PublishFailureCodes.Unknown, failure?.FailureDetail);
    }
}
