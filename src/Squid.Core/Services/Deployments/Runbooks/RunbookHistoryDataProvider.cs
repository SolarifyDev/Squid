using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using TaskState = Squid.Core.Services.Deployments.ServerTask.TaskState;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.Runbooks;

public sealed class RunbookHistoryDataProvider(SquidDbContext dbContext, IRepository repository) : IScopedDependency
{
    private static readonly string[] NonTerminalStates = [TaskState.Pending, TaskState.Executing, TaskState.Cancelling, TaskState.Paused];

    public async Task<bool> LockRunbookAsync(int id, CancellationToken ct)
    {
        return await LockRunbookAsync(id, ct, exclusive: true).ConfigureAwait(false);
    }

    public Task<bool> LockRunbookForRunAsync(int id, CancellationToken ct) => LockRunbookAsync(id, ct, exclusive: false);

    public Task<bool> LockRunbookForPublishAsync(int id, CancellationToken ct) => LockRunbookAsync(id, ct, exclusive: false);

    private async Task<bool> LockRunbookAsync(int id, CancellationToken ct, bool exclusive)
    {
        var rows = exclusive
            ? await dbContext.Database.SqlQuery<int>($"""SELECT id AS "Value" FROM runbook WHERE id = {id} FOR UPDATE""").ToListAsync(ct).ConfigureAwait(false)
            : await dbContext.Database.SqlQuery<int>($"""SELECT id AS "Value" FROM runbook WHERE id = {id} FOR SHARE""").ToListAsync(ct).ConfigureAwait(false);
        return rows.Count != 0;
    }

    public async Task<Space> ReadSpaceForRetentionAsync(int id, CancellationToken ct)
    {
        var rows = await dbContext.Set<Space>().FromSql($"SELECT * FROM space WHERE id = {id} FOR SHARE")
            .AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return rows.SingleOrDefault();
    }

    public Task<List<int>> GetExpiredTaskIdsAsync(int runbookId, int keepCount, DateTimeOffset cutoff, CancellationToken ct)
    {
        var expiredIds = dbContext.Database.SqlQuery<int>($"""
            SELECT id AS "Value"
            FROM (
                SELECT run.id, run.server_task_id, run.created_date,
                    row_number() OVER (PARTITION BY run.environment_id ORDER BY run.created_date DESC, run.id DESC) AS position
                FROM runbook_run AS run
                INNER JOIN server_task AS task ON task.id = run.server_task_id
                WHERE run.runbook_id = {runbookId} AND task.server_task_type = 'Runbook'
                  AND task.project_id = run.project_id AND task.space_id = run.space_id
                  AND task.environment_id = run.environment_id
                  AND task.state IN ('Success', 'Failed', 'Cancelled', 'TimedOut')
                  AND NOT EXISTS (
                      SELECT 1 FROM deployment_execution_checkpoint checkpoint
                      WHERE checkpoint.server_task_id = run.server_task_id
                  )
            ) AS history
            WHERE position > {keepCount} AND created_date < {cutoff}
            """);

        return DeletableRuns(runbookId).Where(run => expiredIds.Contains(run.Id))
            .Select(run => run.ServerTaskId).ToListAsync(ct);
    }

    public async Task DeleteAllHistoryAsync(int runbookId, CancellationToken ct)
    {
        var deletable = DeletableRuns(runbookId);
        var runs = repository.QueryNoTracking<RunbookRun>(run => run.RunbookId == runbookId);
        var hasActiveRuns = await runs.AnyAsync(run => NonTerminalStates.Contains(run.Task.State), ct).ConfigureAwait(false);
        var runTaskIds = runs.Select(run => run.ServerTaskId);
        var hasCheckpoint = await repository.QueryNoTracking<DeploymentExecutionCheckpoint>()
            .AnyAsync(checkpoint => runTaskIds.Contains(checkpoint.ServerTaskId), ct).ConfigureAwait(false);
        if (hasActiveRuns || hasCheckpoint)
            throw new Exceptions.RunbookConflictException("runbook.active_history",
                "This Runbook has unfinished runs or execution checkpoints that still need to be resolved.");

        var taskIds = await deletable.Select(run => run.ServerTaskId).ToListAsync(ct).ConfigureAwait(false);
        await DeleteRunsAsync(runbookId, taskIds, ct).ConfigureAwait(false);

        await repository.ExecuteUpdateAsync<Runbook>(r => r.Id == runbookId && r.PublishedSnapshotId != null,
            update => update.SetProperty(r => r.PublishedSnapshotId, (int?)null), ct).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<RunbookSnapshot>(snapshot => snapshot.RunbookId == runbookId, ct).ConfigureAwait(false);
    }

    // The caller holds the Runbook row lock and transaction for selection and deletion.
    public async Task DeleteRunsAsync(int runbookId, List<int> taskIds, CancellationToken ct)
    {
        if (taskIds.Count == 0) return;

        await repository.ExecuteDeleteAsync<ServerTaskLog>(log => taskIds.Contains(log.ServerTaskId), ct).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<ActivityLog>(log => taskIds.Contains(log.ServerTaskId), ct).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<DeploymentInterruption>(item => taskIds.Contains(item.ServerTaskId), ct).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<RunbookRun>(run => run.RunbookId == runbookId && taskIds.Contains(run.ServerTaskId), ct).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<ServerTaskEntity>(task => taskIds.Contains(task.Id), ct).ConfigureAwait(false);
    }

    private IQueryable<RunbookRun> DeletableRuns(int runbookId)
    {
        var checkpoints = repository.QueryNoTracking<DeploymentExecutionCheckpoint>();
        return repository.QueryNoTracking<RunbookRun>(run =>
            run.RunbookId == runbookId && run.Task.ServerTaskType == RunbookTaskTypes.Runbook
            && run.Task.ProjectId == run.ProjectId && run.Task.SpaceId == run.SpaceId
            && run.Task.EnvironmentId == run.EnvironmentId && !NonTerminalStates.Contains(run.Task.State)
            && !checkpoints.Any(checkpoint => checkpoint.ServerTaskId == run.ServerTaskId));
    }
}
