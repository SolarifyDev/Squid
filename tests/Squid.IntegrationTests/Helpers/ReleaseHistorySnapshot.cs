using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;

namespace Squid.IntegrationTests.Helpers;

/// <summary>
/// Every row that records a release and its deployments, exactly as stored (each row as JSON): the release, its selected packages, its deployments, their server
/// tasks, activity logs, task logs and completions. Taken before and after something that must leave that history alone, the two snapshots must be equal.
/// </summary>
public static class ReleaseHistorySnapshot
{
    public static Task<List<string>> TakeAsync(IRepository repository, int releaseId)
    {
        return repository.Database.SqlQueryRaw<string>("""
            SELECT j AS "Value" FROM (
                SELECT 'release ' || row_to_json(x)::text AS j FROM release x WHERE x.id = {0}
                UNION ALL SELECT 'selected ' || row_to_json(x)::text FROM release_selected_package x WHERE x.release_id = {0}
                UNION ALL SELECT 'deployment ' || row_to_json(x)::text FROM deployment x WHERE x.release_id = {0}
                UNION ALL SELECT 'task ' || row_to_json(t)::text FROM server_task t JOIN deployment d ON d.task_id = t.id WHERE d.release_id = {0}
                UNION ALL SELECT 'activity ' || row_to_json(a)::text FROM activity_log a JOIN deployment d ON d.task_id = a.server_task_id WHERE d.release_id = {0}
                UNION ALL SELECT 'tasklog ' || row_to_json(l)::text FROM server_task_log l JOIN deployment d ON d.task_id = l.server_task_id WHERE d.release_id = {0}
                UNION ALL SELECT 'completion ' || row_to_json(c)::text FROM deployment_completion c JOIN deployment d ON d.id = c.deployment_id WHERE d.release_id = {0}
            ) rows ORDER BY j
            """, releaseId).ToListAsync();
    }

    public static int Count(IEnumerable<string> snapshot, string kind) => snapshot.Count(row => row.StartsWith(kind + " ", StringComparison.Ordinal));
}
