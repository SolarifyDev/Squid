using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.ServerTask;

public partial class ServerTaskService
{
    public async Task<ServerTaskSummaryDto> GetTaskAsync(int taskId, CancellationToken ct = default)
    {
        var task = await _serverTaskDataProvider.GetServerTaskByIdAsync(taskId, ct).ConfigureAwait(false);
        if (task != null)
            await _runbookTaskAccessGuard.EnsureCanViewAsync(task, ct).ConfigureAwait(false);
        
        return MapTask(task);
    }

    public async Task<ServerTaskSummaryDto> GetTaskWithStepsAsync(int taskId, CancellationToken ct = default)
    {
        var task = await _serverTaskDataProvider.GetServerTaskByIdAsync(taskId, ct).ConfigureAwait(false);

        if (task == null) return null;

        await _runbookTaskAccessGuard.EnsureCanViewAsync(task, ct).ConfigureAwait(false);

        var dto = MapTask(task);
        var steps = await _stepReader.ReadAsync(taskId, await _activityLogDataProvider.GetTreeByTaskIdAsync(taskId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

        dto.Steps = steps.Count == 0 ? null : steps;

        return dto;
    }

    public async Task<ServerTaskDetailsDto> GetTaskDetailsAsync(int taskId, bool? verbose = null, int? tail = null, CancellationToken ct = default)
    {
        _ = verbose;

        var task = await _serverTaskDataProvider.GetServerTaskByIdAsync(taskId, ct).ConfigureAwait(false);
        
        if (task == null) return null;
        await _runbookTaskAccessGuard.EnsureCanViewAsync(task, ct).ConfigureAwait(false);

        // Before the logs: whoever follows the task from this number gets every line written while they were read.
        var lastSequenceNumber = await _serverTaskLeaseDataProvider.GetMaxLogSequenceAsync(taskId, ct).ConfigureAwait(false);

        var tailPerNode = NormalizeTail(tail);
        var flatNodes = await _activityLogDataProvider.GetTreeByTaskIdAsync(taskId, ct).ConfigureAwait(false);
        var logs = await _serverTaskLogDataProvider.GetLatestLogsPerNodeAsync(taskId, flatNodes.Select(node => node.Id).ToList(), tailPerNode, ct).ConfigureAwait(false);

        var unscopedLogs = await _serverTaskLogDataProvider
            .GetLatestUnscopedLogsByTaskAsync(taskId, tailPerNode, ct).ConfigureAwait(false);
        
        logs.AddRange(unscopedLogs);

        return new ServerTaskDetailsDto
        {
            Task = await MapTaskWithImportFlagAsync(task, ct).ConfigureAwait(false),
            ActivityLogs = BuildTree(flatNodes, logs, tailPerNode),
            PhysicalLogSize = await _serverTaskLogDataProvider.GetLogCountByTaskIdAsync(taskId, ct).ConfigureAwait(false),
            Progress = BuildProgress(task, flatNodes),
            LastSequenceNumber = lastSequenceNumber == 0 ? null : lastSequenceNumber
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

    public async Task<ServerTaskLogPageDto> GetTaskLogsAsync(int taskId, long? afterSequenceNumber = null, int? take = null, CancellationToken ct = default)
    {
        await EnsureRunbookTaskReadableAsync(taskId, ct).ConfigureAwait(false);
        var pageSize = NormalizePageSize(take);
        
        var logs = await _serverTaskLogDataProvider
            .GetLogsByTaskIdAfterSequenceAsync(taskId, afterSequenceNumber, pageSize + 1, ct).ConfigureAwait(false);

        return BuildLogPage(logs, pageSize);
    }

    public async Task<ServerTaskLogPageDto> GetTaskNodeLogsAsync(int taskId, long nodeId, long? afterSequenceNumber = null, int? take = null, CancellationToken ct = default)
    {
        await EnsureRunbookTaskReadableAsync(taskId, ct).ConfigureAwait(false);
        var pageSize = NormalizePageSize(take);
        
        var logs = await _serverTaskLogDataProvider
            .GetLogsByTaskAndNodeAfterSequenceAsync(taskId, nodeId, afterSequenceNumber, pageSize + 1, ct).ConfigureAwait(false);

        return BuildLogPage(logs, pageSize);
    }

    public async Task<(int TotalCount, List<ServerTaskSummaryDto> Items)> GetTaskListAsync(int projectId, string state = null, int pageIndex = 1, int pageSize = 30, CancellationToken ct = default)
    {
        var skip = (Math.Max(pageIndex, 1) - 1) * pageSize;

        var (totalCount, tasks) = await _serverTaskDataProvider
            .GetServerTasksByProjectAsync(projectId, state, skip, pageSize, ct).ConfigureAwait(false);

        return (totalCount, tasks.Select(MapTask).ToList());
    }

    public async Task<PagedResult<ServerTaskSummaryDto>> ListTasksAsync(ListServerTasksRequest request, CancellationToken ct = default)
    {
        var page = await _serverTaskDataProvider.GetServerTaskPageAsync(request, ct).ConfigureAwait(false);

        return new PagedResult<ServerTaskSummaryDto> { Items = page.Items.Select(MapTask).ToList(), TotalCount = page.TotalCount };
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

    private async Task EnsureRunbookTaskReadableAsync(int taskId, CancellationToken ct)
    {
        var task = await _serverTaskDataProvider.GetServerTaskByIdNoTrackingAsync(taskId, ct).ConfigureAwait(false);
        if (task != null)
            await _runbookTaskAccessGuard.EnsureCanViewAsync(task, ct).ConfigureAwait(false);
    }
}
