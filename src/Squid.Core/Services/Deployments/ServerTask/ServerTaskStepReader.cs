using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;
using ActivityNode = Squid.Core.Persistence.Entities.Deployments.ActivityLog;

namespace Squid.Core.Services.Deployments.ServerTask;

public interface IServerTaskStepReader : IScopedDependency
{
    /// <summary>The task's steps from its activity tree (already read), each with its status, times, targets and, when it failed, its last error.</summary>
    Task<List<ServerTaskStepStatusDto>> ReadAsync(int taskId, IReadOnlyCollection<ActivityNode> nodes, CancellationToken ct = default);
}

/// <summary>What the task wait and the single-task read share: the tree is theirs, and only a failed step costs a query (its last error lines).</summary>
public sealed class ServerTaskStepReader(IServerTaskLogDataProvider logs) : IServerTaskStepReader
{
    public async Task<List<ServerTaskStepStatusDto>> ReadAsync(int taskId, IReadOnlyCollection<ActivityNode> nodes, CancellationToken ct = default)
    {
        var lastErrors = await logs.GetLastLogPerNodeAsync(taskId, ServerTaskStepStatuses.ErrorSources(nodes), ServerTaskLogCategory.Error, ct).ConfigureAwait(false);

        return ServerTaskStepStatuses.Of(nodes, lastErrors);
    }
}
