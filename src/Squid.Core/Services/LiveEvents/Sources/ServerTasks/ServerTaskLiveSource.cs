using System.Globalization;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Settings.ServerTask;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Models.Publishing;
using ActivityLogEntity = Squid.Core.Persistence.Entities.Deployments.ActivityLog;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.LiveEvents.Sources.ServerTasks;

/// <summary>A server task: its state, steps, interruptions, what its scripts reported, and its log. The parts of an event are named in <see cref="ServerTaskLiveUpdateDto"/>.</summary>
public sealed class ServerTaskLiveSource(IServerTaskDataProvider tasks, IActivityLogDataProvider steps, IServerTaskLogDataProvider logs, IRepository repository, ServerTaskProgressWaitSetting setting) : ILiveSource
{
    public string Kind => LiveTopic.ServerTaskKind;

    public async Task<LiveReading> ReadAsync(string id, long? after, int take, CancellationToken ct)
    {
        var taskId = int.Parse(id, CultureInfo.InvariantCulture);
        var task = await tasks.GetServerTaskByIdNoTrackingAsync(taskId, ct).ConfigureAwait(false);

        if (task == null) return null;

        var tree = await steps.GetTreeByTaskIdAsync(taskId, ct).ConfigureAwait(false);
        var interruptions = await ReadInterruptionsAsync(taskId, ct).ConfigureAwait(false);
        var outcomes = PublishOutcomeJson.Read(task.JSON);
        var lines = await ReadLinesAsync(taskId, after, take, ct).ConfigureAwait(false);

        return new LiveReading(ServerTaskService.MapTask(task), [.. tree.Select(Step), .. interruptions, .. outcomes.Select(Output)], lines.Select(Line).ToList(), IsOver(task, tree));
    }

    // The run writes its last line after the task's state, and marks the task's node after that line. A task whose server died never gets there; its time does.
    private bool IsOver(ServerTaskEntity task, List<ActivityLogEntity> tree)
    {
        if (!TaskState.IsTerminal(task.State)) return false;

        return !ServerTaskProgressWaiter.IsOutcomePending(tree) || task.CompletedTime <= DateTimeOffset.UtcNow.AddMilliseconds(-setting.OutcomeSettleMilliseconds);
    }

    private Task<List<ServerTaskLog>> ReadLinesAsync(int taskId, long? after, int take, CancellationToken ct)
        => after == null ? logs.GetLatestLogsByTaskAsync(taskId, take, ct) : logs.GetLogsByTaskIdAfterSequenceAsync(taskId, after, take, ct);

    private async Task<List<LiveItem>> ReadInterruptionsAsync(int taskId, CancellationToken ct)
    {
        var interruptions = await repository.QueryNoTracking<DeploymentInterruption>(i => i.ServerTaskId == taskId)
            .OrderBy(i => i.Id)
            .Select(i => new ServerTaskLiveInterruptionDto { Id = i.Id, IsPending = i.Resolution == null, LastModifiedDate = i.LastModifiedDate })
            .ToListAsync(ct).ConfigureAwait(false);

        return interruptions.Select(i => new LiveItem("interruptions", i.Id, i)).ToList();
    }

    private static LiveItem Step(ActivityLogEntity node) => new("steps", node.Id, new ServerTaskLiveStepDto
    {
        Id = node.Id,
        ParentId = node.ParentId,
        Name = node.Name,
        NodeType = node.NodeType,
        Status = node.Status,
        StartedAt = node.StartedAt,
        EndedAt = node.EndedAt,
        SortOrder = node.SortOrder
    });

    private static LiveItem Output(PublishOutcome outcome) => new("outputs", outcome.MachineId, new ServerTaskLiveOutputDto
    {
        Id = outcome.MachineId,
        Port = outcome.Port,
        Host = outcome.Host,
        FailureCode = outcome.FailureCode,
        FailureDetail = outcome.FailureDetail,
        Part = outcome.Part
    });

    private static LiveLine Line(ServerTaskLog log) => new(log.SequenceNumber, log.Id, new ServerTaskLiveLineDto
    {
        Id = log.Id,
        SequenceNumber = log.SequenceNumber,
        Category = log.Category,
        MessageText = log.MessageText,
        Detail = log.Detail,
        Source = log.Source,
        OccurredAt = log.OccurredAt,
        ActivityNodeId = log.ActivityNodeId
    });
}
