using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Enums.Deployments;

namespace Squid.Core.Services.Deployments.ServerTask;

public interface IServerTaskLogDataProvider : IScopedDependency
{
    Task AddLogAsync(ServerTaskLog log, bool forceSave = true, CancellationToken ct = default);

    Task AddLogsAsync(List<ServerTaskLog> logs, bool forceSave = true, CancellationToken ct = default);

    Task<List<ServerTaskLog>> GetLogsByTaskIdAsync(int serverTaskId, CancellationToken ct = default);

    Task<List<ServerTaskLog>> GetLogsByTaskIdAndCategoryAsync(int serverTaskId, string category, CancellationToken ct = default);

    Task<long> GetLogCountByTaskIdAsync(int serverTaskId, CancellationToken ct = default);

    Task<List<ServerTaskLog>> GetLogsByTaskIdAfterSequenceAsync(int serverTaskId, long? afterSequenceNumber, int take, CancellationToken ct = default);

    Task<List<ServerTaskLog>> GetLogsByTaskAndNodeAfterSequenceAsync(int serverTaskId, long activityNodeId, long? afterSequenceNumber, int take, CancellationToken ct = default);

    Task<List<ServerTaskLog>> GetLatestLogsByTaskAndNodeAsync(int serverTaskId, long activityNodeId, int take, CancellationToken ct = default);

    /// <summary>The last <paramref name="take"/> lines of the task's log, all of its steps together, in sequence order.</summary>
    Task<List<ServerTaskLog>> GetLatestLogsByTaskAsync(int serverTaskId, int take, CancellationToken ct = default);

    Task<List<ServerTaskLog>> GetLatestUnscopedLogsByTaskAsync(int serverTaskId, int take, CancellationToken ct = default);

    /// <summary>The last line of <paramref name="category"/> each of the activity nodes logged (at most one per node), in one query.</summary>
    Task<List<ServerTaskLog>> GetLastLogPerNodeAsync(int serverTaskId, IReadOnlyCollection<long> activityNodeIds, ServerTaskLogCategory category, CancellationToken ct = default);
}

public class ServerTaskLogDataProvider : IServerTaskLogDataProvider
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILiveSignal _live;

    public ServerTaskLogDataProvider(IRepository repository, IUnitOfWork unitOfWork, ILiveSignal live = null)
    {
        _live = live;
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public async Task AddLogAsync(ServerTaskLog log, bool forceSave = true, CancellationToken ct = default)
    {
        await _repository.InsertAsync(log, ct).ConfigureAwait(false);

        if (forceSave)
            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        _live?.Changed(LiveTopic.ServerTask(log.ServerTaskId));
    }

    public async Task AddLogsAsync(List<ServerTaskLog> logs, bool forceSave = true, CancellationToken ct = default)
    {
        if (logs == null || logs.Count == 0)
            return;

        await _repository.InsertAllAsync(logs, ct).ConfigureAwait(false);

        if (forceSave)
            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        foreach (var taskId in logs.Select(log => log.ServerTaskId).Distinct()) _live?.Changed(LiveTopic.ServerTask(taskId));
    }

    public async Task<List<ServerTaskLog>> GetLogsByTaskIdAsync(int serverTaskId, CancellationToken ct = default)
    {
        return await _repository.QueryNoTracking<ServerTaskLog>(l => l.ServerTaskId == serverTaskId)
            .OrderBy(l => l.SequenceNumber)
            .ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<ServerTaskLog>> GetLogsByTaskIdAndCategoryAsync(int serverTaskId, string category, CancellationToken ct = default)
    {
        if (!Enum.TryParse<ServerTaskLogCategory>(category, ignoreCase: true, out var parsedCategory))
            return [];

        return await _repository.QueryNoTracking<ServerTaskLog>(l =>
                l.ServerTaskId == serverTaskId && l.Category == parsedCategory)
            .OrderBy(l => l.SequenceNumber)
            .ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<long> GetLogCountByTaskIdAsync(int serverTaskId, CancellationToken ct = default)
    {
        return await _repository.CountAsync<ServerTaskLog>(l => l.ServerTaskId == serverTaskId, ct).ConfigureAwait(false);
    }

    public async Task<List<ServerTaskLog>> GetLogsByTaskIdAfterSequenceAsync(int serverTaskId, long? afterSequenceNumber, int take, CancellationToken ct = default)
    {
        if (take <= 0)
            return [];

        var query = _repository.QueryNoTracking<ServerTaskLog>(log => log.ServerTaskId == serverTaskId);

        if (afterSequenceNumber.HasValue)
            query = query.Where(log => log.SequenceNumber > afterSequenceNumber.Value);

        return await query
            .OrderBy(log => log.SequenceNumber)
            .Take(take)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<List<ServerTaskLog>> GetLogsByTaskAndNodeAfterSequenceAsync(int serverTaskId, long activityNodeId, long? afterSequenceNumber, int take, CancellationToken ct = default)
    {
        if (take <= 0)
            return [];

        var query = _repository.QueryNoTracking<ServerTaskLog>(log =>
            log.ServerTaskId == serverTaskId && log.ActivityNodeId == activityNodeId);

        if (afterSequenceNumber.HasValue)
            query = query.Where(log => log.SequenceNumber > afterSequenceNumber.Value);

        return await query
            .OrderBy(log => log.SequenceNumber)
            .Take(take)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<List<ServerTaskLog>> GetLatestLogsByTaskAndNodeAsync(int serverTaskId, long activityNodeId, int take, CancellationToken ct = default)
    {
        if (take <= 0)
            return [];

        var logs = await _repository.QueryNoTracking<ServerTaskLog>(log =>
                log.ServerTaskId == serverTaskId && log.ActivityNodeId == activityNodeId)
            .OrderByDescending(log => log.SequenceNumber)
            .Take(take)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return logs.OrderBy(log => log.SequenceNumber).ToList();
    }

    public async Task<List<ServerTaskLog>> GetLatestLogsByTaskAsync(int serverTaskId, int take, CancellationToken ct = default)
    {
        if (take <= 0)
            return [];

        var logs = await _repository.QueryNoTracking<ServerTaskLog>(log => log.ServerTaskId == serverTaskId)
            .OrderByDescending(log => log.SequenceNumber)
            .Take(take)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return logs.OrderBy(log => log.SequenceNumber).ToList();
    }

    public async Task<List<ServerTaskLog>> GetLatestUnscopedLogsByTaskAsync(int serverTaskId, int take, CancellationToken ct = default)
    {
        if (take <= 0)
            return [];

        var logs = await _repository.QueryNoTracking<ServerTaskLog>(log =>
                log.ServerTaskId == serverTaskId && !log.ActivityNodeId.HasValue)
            .OrderByDescending(log => log.SequenceNumber)
            .Take(take)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return logs.OrderBy(log => log.SequenceNumber).ToList();
    }

    public async Task<List<ServerTaskLog>> GetLastLogPerNodeAsync(int serverTaskId, IReadOnlyCollection<long> activityNodeIds, ServerTaskLogCategory category, CancellationToken ct = default)
    {
        if (activityNodeIds == null || activityNodeIds.Count == 0) return [];

        var ids = activityNodeIds.Select(id => (long?)id).ToList();

        return await _repository.QueryNoTracking<ServerTaskLog>(log => log.ServerTaskId == serverTaskId && log.Category == category && ids.Contains(log.ActivityNodeId)).GroupBy(log => log.ActivityNodeId).Select(g => g.OrderByDescending(log => log.SequenceNumber).First()).ToListAsync(ct).ConfigureAwait(false);
    }
}
