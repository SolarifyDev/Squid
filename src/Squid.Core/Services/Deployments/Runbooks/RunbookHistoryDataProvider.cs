using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using TaskState = Squid.Core.Services.Deployments.ServerTask.TaskState;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.Runbooks;

public sealed class RunbookHistoryDataProvider(SquidDbContext dbContext, IRepository repository) : IScopedDependency
{
    internal static readonly string[] TerminalStates = [TaskState.Success, TaskState.Failed, TaskState.Cancelled, TaskState.TimedOut];

    public Task<bool> HasRunRequestAsync(int runbookId, int initiatedBy, Guid key, CancellationToken ct) =>
        dbContext.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM runbook_run_request
            WHERE runbook_id = {runbookId} AND initiated_by = {initiatedBy} AND idempotency_key = {key}
            """).AnyAsync(ct);

    public async Task<bool> LockRunbookAsync(int id, CancellationToken ct)
    {
        return await LockRunbookAsync(id, ct, exclusive: true).ConfigureAwait(false);
    }

    public Task<bool> LockRunbookForRunAsync(int id, CancellationToken ct) => LockRunbookAsync(id, ct, exclusive: false);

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

    public Task<List<int>> GetExpiredTaskIdsAsync(Runbook runbook, int keepCount, DateTimeOffset cutoff, CancellationToken ct)
    {
        var expiredIds = dbContext.Database.SqlQuery<int>($"""
            SELECT id AS "Value"
            FROM (
                SELECT run.id, run.created_date,
                    row_number() OVER (PARTITION BY run.environment_id ORDER BY run.created_date DESC, run.id DESC) AS position
                FROM runbook_run AS run
                WHERE run.runbook_id = {runbook.Id} AND run.project_id = {runbook.ProjectId} AND run.space_id = {runbook.SpaceId}
            ) AS history
            WHERE position > {keepCount} AND created_date < {cutoff}
            """);

        return DeletableRuns(runbook).Where(run => expiredIds.Contains(run.Id))
            .Select(run => run.ServerTaskId).ToListAsync(ct);
    }

    private const int DeleteBatchSize = 500;

    public async Task DeleteAllHistoryAsync(Runbook runbook, CancellationToken ct)
    {
        var deletableTaskIds = DeletableRuns(runbook).Select(run => run.ServerTaskId);
        var hasProtectedRuns = await repository.QueryNoTracking<RunbookRun>(run => run.RunbookId == runbook.Id)
            .AnyAsync(run => !deletableTaskIds.Contains(run.ServerTaskId), ct).ConfigureAwait(false);
        if (hasProtectedRuns)
            throw new RunbookConflictException("runbook.active_history",
                "Every run must have a recognized terminal state, matching task ownership, and no execution checkpoint before deletion.");

        while (true)
        {
            var batch = await DeletableRuns(runbook)
                .OrderBy(run => run.Id)
                .Select(run => run.ServerTaskId)
                .Take(DeleteBatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (batch.Count == 0) break;

            await DeleteRunsAsync(runbook.Id, batch, ct).ConfigureAwait(false);
        }

        await repository.ExecuteUpdateAsync<Runbook>(r => r.Id == runbook.Id && r.PublishedSnapshotId != null,
            update => update.SetProperty(r => r.PublishedSnapshotId, (int?)null), ct).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<RunbookSnapshot>(snapshot => snapshot.RunbookId == runbook.Id, ct).ConfigureAwait(false);
    }

    // The caller holds the Runbook row lock and transaction for selection and deletion.
    public async Task DeleteRunsAsync(int runbookId, List<int> taskIds, CancellationToken ct)
    {
        if (taskIds.Count == 0) return;

        foreach (var batch in taskIds.Chunk(DeleteBatchSize))
        {
            await repository.ExecuteDeleteAsync<ServerTaskLog>(log => batch.Contains(log.ServerTaskId), ct).ConfigureAwait(false);
            await repository.ExecuteDeleteAsync<Squid.Core.Persistence.Entities.Deployments.ActivityLog>(log => batch.Contains(log.ServerTaskId), ct).ConfigureAwait(false);
            await repository.ExecuteDeleteAsync<DeploymentInterruption>(item => batch.Contains(item.ServerTaskId), ct).ConfigureAwait(false);
            await repository.ExecuteDeleteAsync<RunbookRun>(run => run.RunbookId == runbookId && batch.Contains(run.ServerTaskId), ct).ConfigureAwait(false);
            await repository.ExecuteDeleteAsync<ServerTaskEntity>(task => batch.Contains(task.Id), ct).ConfigureAwait(false);
        }
    }

    public Task DeleteUnreferencedSnapshotsAsync(Runbook runbook, CancellationToken ct)
    {
        var referencedSnapshotIds = repository.QueryNoTracking<RunbookRun>(run => run.RunbookId == runbook.Id)
            .Select(run => run.SnapshotId);

        return repository.ExecuteDeleteAsync<RunbookSnapshot>(
            snapshot => snapshot.RunbookId == runbook.Id
                        && snapshot.Id != runbook.PublishedSnapshotId
                        && !referencedSnapshotIds.Contains(snapshot.Id),
            ct);
    }

    private IQueryable<RunbookRun> DeletableRuns(Runbook runbook)
    {
        var checkpoints = repository.QueryNoTracking<DeploymentExecutionCheckpoint>();
        return repository.QueryNoTracking<RunbookRun>(run =>
            run.RunbookId == runbook.Id && run.ProjectId == runbook.ProjectId && run.SpaceId == runbook.SpaceId
            && run.Task.ServerTaskType == RunbookTaskTypes.Runbook
            && run.Task.ProjectId == run.ProjectId && run.Task.SpaceId == run.SpaceId
            && run.Task.EnvironmentId == run.EnvironmentId && TerminalStates.Contains(run.Task.State)
            && !checkpoints.Any(checkpoint => checkpoint.ServerTaskId == run.ServerTaskId));
    }
}
