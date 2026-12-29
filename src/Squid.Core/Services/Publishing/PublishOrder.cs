using Squid.Core.Services.Deployments.ServerTask;
using DeploymentEntity = Squid.Core.Persistence.Entities.Deployments.Deployment;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Publishing;

/// <summary>A deployment with its task, which is null when the task is gone.</summary>
public sealed class DeploymentRun
{
    public DeploymentEntity Deployment { get; init; }

    public ServerTaskEntity Task { get; init; }

    public DateTimeOffset RanAt { get; init; }
}

/// <summary>
/// The one rule for which deployment reached a server last. It is not the one made last: of two for the same place the older may have waited, and then it runs after the newer. Only one runs at a time, so the order in which
/// their tasks started is the order in which they changed the server. One that never started counts from when it was made.
/// </summary>
public static class PublishOrder
{
    /// <summary>The states of a task that is still to run or is running. A paused one waits for a person and is not among them.</summary>
    public static readonly string[] Unfinished = [TaskState.Pending, TaskState.Executing, TaskState.Cancelling];

    /// <summary>The same for rows that are loaded.</summary>
    public static DateTimeOffset RanAtOf(DateTimeOffset created, DateTimeOffset? started) => started ?? created;

    public static IQueryable<DeploymentRun> WithTasks(IQueryable<DeploymentEntity> deployments, IQueryable<ServerTaskEntity> tasks)
    {
        return from d in deployments
               join t in tasks on d.TaskId equals (int?)t.Id into found
               from t in found.DefaultIfEmpty()
               select new DeploymentRun { Deployment = d, Task = t, RanAt = t == null || t.StartTime == null ? d.CreatedDate : t.StartTime.Value };
    }

    public static IOrderedQueryable<DeploymentRun> LastRunFirst(this IQueryable<DeploymentRun> runs) => runs.OrderByDescending(r => r.RanAt).ThenByDescending(r => r.Deployment.Id);

    /// <summary>The id of the deployment that ran last in each environment of each project. By grouping only: a look into every group would read all tasks again for each of them.</summary>
    public static IQueryable<int> LastRunIds(this IQueryable<DeploymentRun> runs)
    {
        var last = runs.GroupBy(r => new { r.Deployment.ProjectId, r.Deployment.EnvironmentId }).Select(g => new { g.Key.ProjectId, g.Key.EnvironmentId, RanAt = g.Max(r => r.RanAt) });

        return from r in runs
               join l in last on new { r.Deployment.ProjectId, r.Deployment.EnvironmentId, r.RanAt } equals new { l.ProjectId, l.EnvironmentId, l.RanAt }
               group r.Deployment.Id by new { r.Deployment.ProjectId, r.Deployment.EnvironmentId } into sameMoment
               select sameMoment.Max();
    }
}
