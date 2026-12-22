using System.Diagnostics;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ActivityLog;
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

/// <summary>One change wakes everyone who waits for a task, and a busy task changes many times a second: one read answers them all, so what the database is asked does not grow with how many wait.</summary>
public sealed class ServerTaskPulses(ILifetimeScope services, ServerTaskProgressWaitSetting setting) : IServerTaskPulses, ISingletonDependency
{
    private readonly Dictionary<int, SharedRead> _next = [];

    public Task<ServerTaskPulse> ReadAsync(int taskId, CancellationToken ct)
    {
        lock (_next)
        {
            if (!_next.TryGetValue(taskId, out var read))
            {
                _next[taskId] = read = new SharedRead();

                // The request of whoever asks first (its sign-in, its HttpContext) must not flow into reads that serve everyone.
                using (ExecutionContext.SuppressFlow()) _ = Task.Run(() => ReadWhileAskedAsync(taskId, read));
            }

            read.IsAsked = true;

            return read.Answer.Task.WaitAsync(ct);
        }
    }

    private async Task ReadWhileAskedAsync(int taskId, SharedRead read)
    {
        while (BeginNext(taskId, read) is { } next)
        {
            var clock = Stopwatch.StartNew();

            await AnswerAsync(taskId, read).ConfigureAwait(false);

            var rest = TimeSpan.FromMilliseconds(setting.ReadGapMilliseconds) - clock.Elapsed;

            if (rest > TimeSpan.Zero) await Task.Delay(rest).ConfigureAwait(false);

            read = next;
        }
    }

    // Whoever asks from here on gets the next read: this one may already have passed what they were woken for. Null when nobody asked.
    private SharedRead BeginNext(int taskId, SharedRead read)
    {
        lock (_next)
        {
            if (read.IsAsked) return _next[taskId] = new SharedRead();

            _next.Remove(taskId);

            return null;
        }
    }

    private async Task AnswerAsync(int taskId, SharedRead read)
    {
        try
        {
            read.Answer.SetResult(await ReadOnceAsync(taskId).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            read.Answer.SetException(ex);

            // Everyone who asked may have left: then nobody else looks at the failure.
            _ = read.Answer.Task.Exception;
        }
    }

    private async Task<ServerTaskPulse> ReadOnceAsync(int taskId)
    {
        await using var scope = services.BeginLifetimeScope();

        var task = await scope.Resolve<IServerTaskDataProvider>().GetServerTaskByIdNoTrackingAsync(taskId).ConfigureAwait(false);

        if (task == null) return null;

        var lastLine = await scope.Resolve<IServerTaskLogDataProvider>().GetLatestLogsByTaskAsync(taskId, 1).ConfigureAwait(false);
        var running = await scope.Resolve<IActivityLogDataProvider>().GetRunningNodesAsync(taskId).ConfigureAwait(false);

        return new ServerTaskPulse(task, lastLine.SingleOrDefault(), running);
    }

    private sealed class SharedRead
    {
        public TaskCompletionSource<ServerTaskPulse> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsAsked { get; set; }
    }
}
