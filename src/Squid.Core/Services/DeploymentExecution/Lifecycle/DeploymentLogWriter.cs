using Squid.Core.Persistence;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Enums.Deployments;

namespace Squid.Core.Services.DeploymentExecution.Lifecycle;

/// <summary>Each write completes after its database transaction commits. A streamed chunk is one atomic save.</summary>
public sealed class DeploymentLogWriter(DbContextOptions<SquidDbContext> dbOptions) : IDeploymentLogWriter
{
    public async Task<ActivityLog> AddActivityNodeAsync(int taskId, long? parentId, string name, DeploymentActivityLogNodeType nodeType, DeploymentActivityLogNodeStatus status, int sortOrder, CancellationToken ct = default)
    {
        var node = new ActivityLog
        {
            ServerTaskId = taskId,
            ParentId = parentId,
            Name = name,
            NodeType = nodeType,
            Status = status,
            StartedAt = DateTimeOffset.UtcNow,
            SortOrder = sortOrder
        };

        await using var db = CreateContext();
        await db.AddAsync(node, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return node;
    }

    public async Task UpdateActivityNodeStatusAsync(long nodeId, DeploymentActivityLogNodeStatus status, DateTimeOffset? endedAt = null, CancellationToken ct = default)
    {
        await using var db = CreateContext();

        await db.Set<ActivityLog>()
            .Where(n => n.Id == nodeId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(n => n.Status, status)
                .SetProperty(n => n.EndedAt, endedAt)
                .SetProperty(n => n.LastModifiedDate, DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
    }

    // The task is already terminal. Reconcile interrupted activity without changing completed steps or actions.
    public async Task TryCloseRunningNodesAsync(int taskId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var db = CreateContext();
            var endedAt = DateTimeOffset.UtcNow;
            await db.Set<ActivityLog>()
                .Where(node => node.ServerTaskId == taskId && node.Status == DeploymentActivityLogNodeStatus.Running)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(node => node.Status, DeploymentActivityLogNodeStatus.Failed)
                    .SetProperty(node => node.EndedAt, endedAt)
                    .SetProperty(node => node.LastModifiedDate, endedAt), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to close the activity log for terminal task {TaskId}", taskId);
        }
    }

    public Task AddLogAsync(int taskId, long sequenceNumber, ServerTaskLogCategory category, string message, string source, long? activityNodeId = null, DateTimeOffset? occurredAt = null, CancellationToken ct = default)
        => PersistAsync(new[]
        {
            new ServerTaskLog
            {
                ServerTaskId = taskId,
                ActivityNodeId = activityNodeId,
                Category = category,
                MessageText = message,
                Source = source,
                OccurredAt = occurredAt ?? DateTimeOffset.UtcNow,
                SequenceNumber = sequenceNumber
            }
        }, ct);

    public Task AddLogsAsync(int taskId, IReadOnlyCollection<ServerTaskLogWriteEntry> entries, CancellationToken ct = default)
    {
        if (entries == null || entries.Count == 0) return Task.CompletedTask;

        return PersistAsync(entries.Select(entry => new ServerTaskLog
        {
            ServerTaskId = taskId,
            ActivityNodeId = entry.ActivityNodeId,
            Category = entry.Category,
            MessageText = entry.MessageText,
            Detail = entry.Detail,
            Source = entry.Source,
            OccurredAt = entry.OccurredAt ?? DateTimeOffset.UtcNow,
            SequenceNumber = entry.SequenceNumber
        }), ct);
    }

    private async Task PersistAsync(IEnumerable<ServerTaskLog> entries, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.AddRangeAsync(entries, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;

    public async Task<long> GetLastLogSequenceAsync(int taskId, CancellationToken ct = default)
    {
        await FlushAsync(ct).ConfigureAwait(false);

        await using var db = CreateContext();

        return await db.Set<ServerTaskLog>().Where(l => l.ServerTaskId == taskId).MaxAsync(l => (long?)l.SequenceNumber, ct).ConfigureAwait(false) ?? 0;
    }

    public async Task<List<ActivityLog>> GetTreeByTaskIdAsync(int serverTaskId, CancellationToken ct = default)
    {
        await using var db = CreateContext();

        return await db.Set<ActivityLog>()
            .AsNoTracking()
            .Where(n => n.ServerTaskId == serverTaskId)
            .OrderBy(n => n.SortOrder)
            .ToListAsync(ct).ConfigureAwait(false);
    }

    private SquidDbContext CreateContext() => new(dbOptions);
}
