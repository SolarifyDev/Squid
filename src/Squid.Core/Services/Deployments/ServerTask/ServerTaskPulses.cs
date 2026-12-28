using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.ServerTask;
using Squid.Message.Enums.Deployments;

namespace Squid.Core.Services.Deployments.ServerTask;

/// <summary>What somebody who waits for a task needs to know whether to wait on: the task, its last line and the nodes that run now. The task is read first, so the rest is at least as new.</summary>
public sealed record ServerTaskPulse(Persistence.Entities.Deployments.ServerTask Task, ServerTaskLog LastLine, IReadOnlyCollection<Persistence.Entities.Deployments.ActivityLog> RunningNodes)
{
    /// <summary>The task finished, but its run has not yet stored the line that says how: it marks the task's node after that line.</summary>
    public bool IsOutcomePending => TaskState.IsTerminal(Task.State) && ServerTaskProgressWaiter.IsOutcomePending(RunningNodes);

    public string CurrentStep => RunningNodes.Where(n => n.NodeType == DeploymentActivityLogNodeType.Step).MaxBy(n => n.SortOrder)?.Name;
}

public interface IServerTaskPulses
{
    /// <summary>The task as read after this call was made; null when no task has the id. Everyone on this server who asks about one task shares the read, and there is one per <see cref="ServerTaskProgressWaitSetting.ReadGapMilliseconds"/> at most.</summary>
    Task<ServerTaskPulse> ReadAsync(int taskId, CancellationToken ct);
}

public sealed class ServerTaskPulses : IServerTaskPulses, ISingletonDependency
{
    private readonly ILifetimeScope _services;
    private readonly SharedReads<int, ServerTaskPulse> _reads;

    public ServerTaskPulses(ILifetimeScope services, ServerTaskProgressWaitSetting setting)
    {
        _services = services;
        _reads = new SharedReads<int, ServerTaskPulse>(ReadOnceAsync, () => TimeSpan.FromMilliseconds(setting.ReadGapMilliseconds));
    }

    public Task<ServerTaskPulse> ReadAsync(int taskId, CancellationToken ct) => _reads.ReadAsync(taskId, ct);

    private async Task<ServerTaskPulse> ReadOnceAsync(int taskId)
    {
        await using var scope = _services.BeginLifetimeScope();

        var task = await scope.Resolve<IServerTaskDataProvider>().GetServerTaskByIdNoTrackingAsync(taskId).ConfigureAwait(false);

        if (task == null) return null;

        var lastLine = await scope.Resolve<IServerTaskLogDataProvider>().GetLatestLogsByTaskAsync(taskId, 1).ConfigureAwait(false);
        var running = await scope.Resolve<IActivityLogDataProvider>().GetRunningNodesAsync(taskId).ConfigureAwait(false);

        return new ServerTaskPulse(task, lastLine.SingleOrDefault(), running);
    }
}
