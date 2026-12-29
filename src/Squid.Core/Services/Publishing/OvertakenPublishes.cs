using Squid.Core.Persistence.Db;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using DeploymentEntity = Squid.Core.Persistence.Entities.Deployments.Deployment;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Publishing;

/// <summary>A publish that waited for its turn while a newer one of the same app went online.</summary>
public interface IOvertakenPublishes : IScopedDependency
{
    /// <summary>The version that went online on every server this deployment is for, from a deployment made after it, and after the time it was planned for; null when there is none.</summary>
    Task<string> FindNewerOnlineAsync(DeploymentEntity deployment, CancellationToken ct);

    /// <summary>Keeps why with the task, and that nothing of it was started: whoever asks what ran last must not find it.</summary>
    Task RecordAsync(int taskId, PublishOvertakenException reason, CancellationToken ct);
}

public sealed class OvertakenPublishes(IRepository repository) : IOvertakenPublishes
{
    public async Task<string> FindNewerOnlineAsync(DeploymentEntity deployment, CancellationToken ct)
    {
        // One planned for later did not wait while others went online before its time: somebody wants that version then.
        var planned = DeploymentTargetFinder.ParseRequestPayload(deployment.Json).QueueTime;

        var newer = from d in repository.QueryNoTracking<DeploymentEntity>(d => d.ProjectId == deployment.ProjectId && d.EnvironmentId == deployment.EnvironmentId && d.Id > deployment.Id && (planned == null || d.CreatedDate > planned))
                    join t in repository.QueryNoTracking<ServerTaskEntity>(t => t.State == TaskState.Success) on d.TaskId equals (int?)t.Id
                    join r in repository.QueryNoTracking<ReleaseEntity>() on d.ReleaseId equals r.Id
                    orderby d.Id descending
                    select new { Deployment = d, r.Version };

        var found = await newer.ToListAsync(ct).ConfigureAwait(false);

        return found.FirstOrDefault(n => Replaces(n.Deployment, deployment))?.Version;
    }

    public async Task RecordAsync(int taskId, PublishOvertakenException reason, CancellationToken ct)
    {
        var stored = await repository.QueryNoTracking<ServerTaskEntity>(t => t.Id == taskId).Select(t => t.JSON).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var json = PublishOutcomeJson.With(stored, new PublishOutcome { FailureCode = AppSetupResultCodes.Superseded, FailureDetail = reason.Version });

        await repository.ExecuteUpdateAsync<ServerTaskEntity>(t => t.Id == taskId, s => s.SetProperty(t => t.JSON, json).SetProperty(t => t.ErrorMessage, reason.Message).SetProperty(t => t.StartTime, (DateTimeOffset?)null), ct).ConfigureAwait(false);
    }

    /// <summary>Whether the newer deployment did all of what the older one is to do. One made by hand can leave servers or steps out, and then the older one still has work of its own.</summary>
    internal static bool Replaces(DeploymentEntity newer, DeploymentEntity older)
    {
        if (newer.MachineId != older.MachineId || DeploymentTargetFinder.ParseRequestPayload(newer.Json).SkipActionIds is { Count: > 0 }) return false;

        var reached = DeploymentTargetFinder.ParseTargetSelection(newer.Json);
        var wanted = DeploymentTargetFinder.ParseTargetSelection(older.Json);

        if (!reached.ExcludedMachineIds.IsSubsetOf(wanted.ExcludedMachineIds)) return false;

        return reached.SpecificMachineIds.Count == 0 || wanted.SpecificMachineIds.Count > 0 && wanted.SpecificMachineIds.IsSubsetOf(reached.SpecificMachineIds);
    }
}
