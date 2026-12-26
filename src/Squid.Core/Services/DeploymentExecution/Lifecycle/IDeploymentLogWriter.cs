using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Enums.Deployments;

namespace Squid.Core.Services.DeploymentExecution.Lifecycle;

/// <summary>
/// Thread-safe writer for deployment activity nodes and task logs.
/// Log writes are buffered in a Channel and batch-flushed to DB every 300ms. AddLogAsync/AddLogsAsync enqueue before they return, in call order,
/// and a flush commits a prefix of the queue: a caller that numbers lines and enqueues them under one lock gets commits in number order.
/// Activity node operations write synchronously (must return IDs / timely status).
/// </summary>
public interface IDeploymentLogWriter : ISingletonDependency
{
    Task<ActivityLog> AddActivityNodeAsync(int taskId, long? parentId, string name, DeploymentActivityLogNodeType nodeType, DeploymentActivityLogNodeStatus status, int sortOrder, CancellationToken ct = default);

    Task UpdateActivityNodeStatusAsync(long nodeId, DeploymentActivityLogNodeStatus status, DateTimeOffset? endedAt = null, CancellationToken ct = default);

    Task TryCloseRunningNodesAsync(int taskId);

    Task AddLogAsync(int taskId, long sequenceNumber, ServerTaskLogCategory category, string message, string source, long? activityNodeId = null, DateTimeOffset? occurredAt = null, CancellationToken ct = default);

    Task AddLogsAsync(int taskId, IReadOnlyCollection<ServerTaskLogWriteEntry> entries, CancellationToken ct = default);

    Task FlushAsync(CancellationToken ct = default);

    /// <summary>The highest log sequence number the task has, after flushing pending entries; 0 when it has none.</summary>
    Task<long> GetLastLogSequenceAsync(int taskId, CancellationToken ct = default);

    Task<List<ActivityLog>> GetTreeByTaskIdAsync(int serverTaskId, CancellationToken ct = default);
}
