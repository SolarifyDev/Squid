using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Publishing.Https;

/// <summary>Which servers have to be told anew which name leads to which app. Kept in the database, on its clock, so nothing is lost when a deployment is stopped or this server goes down.</summary>
public interface IAppAddressSchedule : IScopedDependency
{
    /// <summary>Said before the containers of an app change, or a name goes: whatever happens next, the servers are told soon.</summary>
    Task ExpectChangeAsync(IReadOnlyCollection<int> machineIds, CancellationToken ct);

    Task<List<int>> FindDueAsync(int atMost, CancellationToken ct);

    /// <summary>A new number for a list that is read after this; null when the server has no https now, or, with <paramref name="onlyWhenDue"/>, when somebody else has taken it. Until <see cref="EndAsync"/> it stays due.</summary>
    Task<long?> TakeAsync(int machineId, bool onlyWhenDue, CancellationToken ct);

    /// <summary>Whether a deployment of an app with a name there can still change its containers, other than this one.</summary>
    Task<bool> IsDeployingAsync(int machineId, int? exceptTaskId, CancellationToken ct);

    /// <summary>Does nothing when there was another change after this number.</summary>
    Task EndAsync(int machineId, long revision, bool again, CancellationToken ct);
}

public sealed class AppAddressSchedule(IRepository repository, HttpsProxySetting setting) : IAppAddressSchedule
{
    private static readonly string[] Unfinished = [TaskState.Executing, TaskState.Cancelling, TaskState.Paused];

    // The time is part of the number, so it is higher than any the server has also after a backup of the database was restored.
    public async Task ExpectChangeAsync(IReadOnlyCollection<int> machineIds, CancellationToken ct)
    {
        var ids = machineIds.ToArray();

        await repository.Database.ExecuteSqlInterpolatedAsync($"UPDATE server_https SET apps_revision = GREATEST(apps_revision + 1, (extract(epoch FROM clock_timestamp()) * 1000)::bigint), apps_due_date = now() + {setting.AppsRetry} WHERE machine_id = ANY({ids})", ct).ConfigureAwait(false);
    }

    public Task<List<int>> FindDueAsync(int atMost, CancellationToken ct) => repository.Database.SqlQuery<int>($"SELECT machine_id AS \"Value\" FROM server_https WHERE state = {ServerHttpsStates.On} AND (apps_due_date IS NULL OR apps_due_date <= now()) ORDER BY apps_due_date NULLS FIRST LIMIT {atMost}").ToListAsync(ct);

    public async Task<long?> TakeAsync(int machineId, bool onlyWhenDue, CancellationToken ct)
    {
        var taken = await repository.Database.SqlQuery<long>($"UPDATE server_https SET apps_revision = GREATEST(apps_revision + 1, (extract(epoch FROM clock_timestamp()) * 1000)::bigint), apps_due_date = now() + {setting.AppPatience + setting.AppsRetry} WHERE machine_id = {machineId} AND state = {ServerHttpsStates.On} AND (NOT {onlyWhenDue} OR apps_due_date IS NULL OR apps_due_date <= now()) RETURNING apps_revision AS \"Value\"").ToListAsync(ct).ConfigureAwait(false);

        return taken.Count == 0 ? null : taken[0];
    }

    public Task<bool> IsDeployingAsync(int machineId, int? exceptTaskId, CancellationToken ct)
    {
        var open = from a in repository.QueryNoTracking<AppAddress>(a => a.MachineId == machineId)
                   join t in repository.QueryNoTracking<ServerTask>(t => (exceptTaskId == null || t.Id != exceptTaskId) && Unfinished.Contains(t.State)) on new { a.ProjectId, a.EnvironmentId } equals new { t.ProjectId, t.EnvironmentId }
                   select t.Id;

        return open.AnyAsync(ct);
    }

    public Task EndAsync(int machineId, long revision, bool again, CancellationToken ct) => repository.Database.ExecuteSqlInterpolatedAsync($"UPDATE server_https SET apps_due_date = now() + {(again ? setting.AppsRetry : setting.AppsRepeat)} WHERE machine_id = {machineId} AND apps_revision = {revision}", ct);
}
