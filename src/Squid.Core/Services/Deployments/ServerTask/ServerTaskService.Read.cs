using Squid.Message.Models.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.ServerTask;

public partial class ServerTaskService
{
    private async Task<Persistence.Entities.Deployments.ServerTask> GetVisibleTaskAsync(int taskId, CancellationToken ct, int? spaceId)
    {
        var task = await _serverTaskDataProvider.GetServerTaskByIdAsync(taskId, ct, spaceId).ConfigureAwait(false);

        if (task == null)
            throw new Exceptions.ServerTaskNotFoundException(taskId);

        return task;
    }

    public async Task<ServerTaskSummaryDto> GetTaskAsync(int taskId, CancellationToken ct = default, int? spaceId = null)
    {
        var task = await GetVisibleTaskAsync(taskId, ct, spaceId).ConfigureAwait(false);

        return MapTask(task);
    }

    public async Task<ServerTaskDetailsDto> GetTaskDetailsAsync(int taskId, bool? verbose = null, int? tail = null, CancellationToken ct = default, int? spaceId = null)
    {
        _ = verbose;

        var task = await GetVisibleTaskAsync(taskId, ct, spaceId).ConfigureAwait(false);

        var tailPerNode = NormalizeTail(tail);
        var flatNodes = await _activityLogDataProvider.GetTreeByTaskIdAsync(taskId, ct).ConfigureAwait(false);
        var logs = new List<Persistence.Entities.Deployments.ServerTaskLog>();

        foreach (var node in flatNodes)
        {
            var nodeLogs = await _serverTaskLogDataProvider
                .GetLatestLogsByTaskAndNodeAsync(taskId, node.Id, tailPerNode, ct).ConfigureAwait(false);
            
            logs.AddRange(nodeLogs);
        }

        var unscopedLogs = await _serverTaskLogDataProvider
            .GetLatestUnscopedLogsByTaskAsync(taskId, tailPerNode, ct).ConfigureAwait(false);
        
        logs.AddRange(unscopedLogs);

        return new ServerTaskDetailsDto
        {
            Task = await MapTaskWithImportFlagAsync(task, ct).ConfigureAwait(false),
            ActivityLogs = BuildTree(flatNodes, logs, tailPerNode),
            PhysicalLogSize = await _serverTaskLogDataProvider.GetLogCountByTaskIdAsync(taskId, ct).ConfigureAwait(false),
            Progress = BuildProgress(task, flatNodes)
        };
    }

    public Task<bool> IsImportedAsync(int serverTaskId, CancellationToken ct = default) => _serverTaskDataProvider.IsImportedAsync(serverTaskId, ct);

    // The details read is what the deployment page polls, so it carries the read-only marker that hides task controls.
    private async Task<ServerTaskSummaryDto> MapTaskWithImportFlagAsync(Persistence.Entities.Deployments.ServerTask task, CancellationToken ct)
    {
        var dto = MapTask(task);

        dto.IsImported = await IsImportedAsync(task.Id, ct).ConfigureAwait(false);

        return dto;
    }

    public async Task<ServerTaskLogPageDto> GetTaskLogsAsync(int taskId, long? afterSequenceNumber = null, int? take = null, CancellationToken ct = default, int? spaceId = null)
    {
        await GetVisibleTaskAsync(taskId, ct, spaceId).ConfigureAwait(false);

        var pageSize = NormalizePageSize(take);
        
        var logs = await _serverTaskLogDataProvider
            .GetLogsByTaskIdAfterSequenceAsync(taskId, afterSequenceNumber, pageSize + 1, ct).ConfigureAwait(false);

        return BuildLogPage(logs, pageSize);
    }

    public async Task<ServerTaskLogPageDto> GetTaskNodeLogsAsync(int taskId, long nodeId, long? afterSequenceNumber = null, int? take = null, CancellationToken ct = default, int? spaceId = null)
    {
        await GetVisibleTaskAsync(taskId, ct, spaceId).ConfigureAwait(false);

        var pageSize = NormalizePageSize(take);
        
        var logs = await _serverTaskLogDataProvider
            .GetLogsByTaskAndNodeAfterSequenceAsync(taskId, nodeId, afterSequenceNumber, pageSize + 1, ct).ConfigureAwait(false);

        return BuildLogPage(logs, pageSize);
    }

    public async Task<(int TotalCount, List<ServerTaskSummaryDto> Items)> GetTaskListAsync(int projectId, string state = null, int pageIndex = 1, int pageSize = 30, CancellationToken ct = default, int? spaceId = null)
    {
        var skip = (Math.Max(pageIndex, 1) - 1) * pageSize;

        var (totalCount, tasks) = await _serverTaskDataProvider
            .GetServerTasksByProjectAsync(projectId, state, skip, pageSize, ct, spaceId).ConfigureAwait(false);

        return (totalCount, tasks.Select(MapTask).ToList());
    }

    private static ServerTaskLogPageDto BuildLogPage(List<Persistence.Entities.Deployments.ServerTaskLog> logs, int pageSize)
    {
        var hasMore = logs.Count > pageSize;
        var pageItems = hasMore ? logs.Take(pageSize).ToList() : logs;
        var lastSequence = pageItems.Count == 0 ? (long?)null : pageItems[^1].SequenceNumber;

        return new ServerTaskLogPageDto
        {
            Items = pageItems.Select(MapLog).ToList(),
            HasMore = hasMore,
            LastSequenceNumber = lastSequence,
            NextAfterSequenceNumber = lastSequence
        };
    }
}
