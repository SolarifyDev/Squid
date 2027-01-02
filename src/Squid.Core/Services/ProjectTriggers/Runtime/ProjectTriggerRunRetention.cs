using Squid.Core.Persistence;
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

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<int> PurgeExpiredRunsAsync(CancellationToken ct = default)
    {
        var cutoff = _time.GetUtcNow() - DefaultRetention;

        await using var scope = lifetimeScope.BeginLifetimeScope();
        var db = scope.Resolve<SquidDbContext>();

        if (!db.Database.IsRelational()) return 0;

        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM project_trigger_run
            WHERE ctid IN (
                SELECT ctid
                FROM project_trigger_run
                WHERE status = ANY({TerminalStatuses})
                  AND completed_at IS NOT NULL
                  AND completed_at < {cutoff}
                ORDER BY completed_at, id
                LIMIT {BatchSize}
            )
            """, ct).ConfigureAwait(false);
    }
}
