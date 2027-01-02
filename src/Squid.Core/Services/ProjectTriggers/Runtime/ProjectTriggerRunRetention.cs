using Squid.Core.Persistence;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Runtime;

public interface IProjectTriggerRunRetention : IScopedDependency
{
    Task<int> PurgeExpiredRunsAsync(CancellationToken ct = default);
}

public sealed class ProjectTriggerRunRetention(ILifetimeScope lifetimeScope, TimeProvider time = null)
    : IProjectTriggerRunRetention
{
    internal static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(30);
    internal const int BatchSize = 500;
    private static readonly string[] TerminalStatuses =
    [
        ProjectTriggerRunStatuses.Skipped,
        ProjectTriggerRunStatuses.Failed,
        ProjectTriggerRunStatuses.ReleaseCreated,
        ProjectTriggerRunStatuses.Dispatched
    ];
    private static readonly string[] NonTerminalTaskStates =
    [
        TaskState.Pending,
        TaskState.Executing,
        TaskState.Paused,
        TaskState.Cancelling
    ];

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<int> PurgeExpiredRunsAsync(CancellationToken ct = default)
    {
        var cutoff = _time.GetUtcNow() - DefaultRetention;

        await using var scope = lifetimeScope.BeginLifetimeScope();
        var db = scope.Resolve<SquidDbContext>();

        if (!db.Database.IsRelational()) return 0;

        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH latest_release_run AS (
                SELECT DISTINCT ON (lr.trigger_id) lr.id
                FROM project_trigger_run lr
                JOIN release rel ON rel.id = lr.release_id
                WHERE lr.status = {ProjectTriggerRunStatuses.ReleaseCreated}
                  AND lr.action_type = {ProjectTriggerActions.CreateRelease}
                ORDER BY lr.trigger_id, rel.created_date DESC, rel.id DESC, lr.id DESC
            )
            DELETE FROM project_trigger_run
            WHERE ctid IN (
                SELECT r.ctid
                FROM project_trigger_run r
                WHERE r.status = ANY({TerminalStatuses})
                  AND r.completed_at IS NOT NULL
                  AND r.completed_at < {cutoff}
                  AND r.id NOT IN (SELECT id FROM latest_release_run)
                  AND (
                      r.task_id IS NULL
                      OR NOT EXISTS (
                          SELECT 1
                          FROM server_task st
                          WHERE st.id = r.task_id
                            AND st.state = ANY({NonTerminalTaskStates})
                      )
                  )
                ORDER BY r.completed_at, r.id
                LIMIT {BatchSize}
            )
            """, ct).ConfigureAwait(false);
    }
}
