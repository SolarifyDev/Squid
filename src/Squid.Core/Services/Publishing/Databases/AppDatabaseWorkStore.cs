using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Apps;

namespace Squid.Core.Services.Publishing.Databases;

/// <summary>The backups, restores and deletions of the databases Squid made for apps. Everything that decides who may go on is one statement, so of two at once only one does.</summary>
public interface IAppDatabaseWorkStore : IScopedDependency
{
    /// <summary>Null while another one for the same database is not over.</summary>
    Task<int?> AddAsync(AppDatabaseWork work, CancellationToken ct);

    Task<AppDatabaseWork> FindAsync(int id, CancellationToken ct);

    /// <summary>What is known of these databases, the newest first: everything whose backup is on the server, and the last of the rest.</summary>
    Task<List<AppDatabaseWork>> FindOfAsync(int volumeId, int last, CancellationToken ct);

    /// <summary>What people are called, by their number.</summary>
    Task<Dictionary<int, string>> FindNamesAsync(IReadOnlyCollection<int> userIds, CancellationToken ct);

    /// <summary>False when it was taken before: a job can come twice.</summary>
    Task<bool> TakeAsync(int id, DateTimeOffset now, CancellationToken ct);

    /// <summary>Writes down how it ended, and which backups are on the server. False when it was over already.</summary>
    Task<bool> EndAsync(AppDatabaseWork work, DatabaseWorkResult answer, DateTimeOffset now, CancellationToken ct);

    /// <summary>The databases that need their backup of the day, and no more than may be worked on beside those that are.</summary>
    Task<List<ServerVolume>> FindDueAsync(DateTimeOffset now, CancellationToken ct);

    Task ForgetOldAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>All that is known of a database that is gone.</summary>
    Task ForgetAsync(int volumeId, CancellationToken ct);
}

public sealed class AppDatabaseWorkStore(IRepository repository, IUnitOfWork unitOfWork, AppDatabaseSetting setting) : IAppDatabaseWorkStore
{
    public async Task<int?> AddAsync(AppDatabaseWork work, CancellationToken ct)
    {
        await EndLostAsync(work.CreatedDate, ct).ConfigureAwait(false);

        try
        {
            await repository.InsertAsync(work, ct).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            return work.Id;
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            repository.Detach(work);

            return null;
        }
    }

    public Task<AppDatabaseWork> FindAsync(int id, CancellationToken ct) => repository.QueryNoTracking<AppDatabaseWork>(w => w.Id == id).FirstOrDefaultAsync(ct);

    public async Task<List<AppDatabaseWork>> FindOfAsync(int volumeId, int last, CancellationToken ct)
    {
        var newest = repository.QueryNoTracking<AppDatabaseWork>(w => w.VolumeId == volumeId).OrderByDescending(w => w.Id).Take(last).Select(w => w.Id);

        return await repository.QueryNoTracking<AppDatabaseWork>(w => w.VolumeId == volumeId && (w.IsOnServer || newest.Contains(w.Id))).OrderByDescending(w => w.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    public Task<Dictionary<int, string>> FindNamesAsync(IReadOnlyCollection<int> userIds, CancellationToken ct) => repository.QueryNoTracking<UserAccount>(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName ?? u.UserName, ct);

    public async Task<bool> TakeAsync(int id, DateTimeOffset now, CancellationToken ct)
    {
        return await repository.ExecuteUpdateAsync<AppDatabaseWork>(w => w.Id == id && w.StartedDate == null && w.EndedDate == null, set => set.SetProperty(w => w.StartedDate, now), ct).ConfigureAwait(false) > 0;
    }

    public async Task<bool> EndAsync(AppDatabaseWork work, DatabaseWorkResult answer, DateTimeOffset now, CancellationToken ct)
    {
        var file = work.Kind == AppDatabaseWorkKinds.Restore && answer is { Code: null, IsSavedBefore: false } ? null : work.File;
        var size = work.Kind == AppDatabaseWorkKinds.Backup ? answer.Size : null;

        var ended = await repository.ExecuteUpdateAsync<AppDatabaseWork>(
            w => w.Id == work.Id && w.EndedDate == null,
            set => set.SetProperty(w => w.EndedDate, now).SetProperty(w => w.Code, answer.Code).SetProperty(w => w.Detail, answer.Detail).SetProperty(w => w.File, file).SetProperty(w => w.SizeBytes, size).SetProperty(w => w.IsMuchSmaller, answer.IsMuchSmaller), ct).ConfigureAwait(false) > 0;

        if (answer.Backups != null) await repository.ExecuteUpdateAsync<AppDatabaseWork>(w => w.VolumeId == work.VolumeId && w.File != null, set => set.SetProperty(w => w.IsOnServer, w => answer.Backups.Contains(w.File)), ct).ConfigureAwait(false);

        return ended;
    }

    public async Task<List<ServerVolume>> FindDueAsync(DateTimeOffset now, CancellationToken ct)
    {
        await EndLostAsync(now, ct).ConfigureAwait(false);

        var free = setting.MaxAtOnce - await repository.QueryNoTracking<AppDatabaseWork>(w => w.EndedDate == null).CountAsync(ct).ConfigureAwait(false);

        if (free <= 0) return [];

        var since = BackupDueSince(now);
        var again = now - setting.BackupAgainAfter;
        var backups = repository.QueryNoTracking<AppDatabaseWork>(w => w.Kind == AppDatabaseWorkKinds.Backup);
        var open = repository.QueryNoTracking<AppDatabaseWork>(w => w.EndedDate == null);
        var projects = repository.QueryNoTracking<Project>();
        var machines = repository.QueryNoTracking<Machine>(m => !m.IsDisabled);

        return await repository.QueryNoTracking<ServerVolume>(v => v.Kind == ServerVolumeKinds.Database && v.IsMade && v.CreatedDate < since)
            .Where(v => projects.Any(p => p.Id == v.ProjectId) && machines.Any(m => m.Id == v.MachineId && m.SpaceId == v.SpaceId))
            .Where(v => !open.Any(w => w.VolumeId == v.Id) && !backups.Any(w => w.VolumeId == v.Id && (w.CreatedDate > again || (w.CreatedDate >= since && w.EndedDate != null && w.Code == null))))
            .OrderBy(v => backups.Where(w => w.VolumeId == v.Id).Max(w => (DateTimeOffset?)w.CreatedDate) ?? DateTimeOffset.MinValue).ThenBy(v => v.Id).Take(free).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task ForgetOldAsync(DateTimeOffset now, CancellationToken ct)
    {
        var old = now - setting.KeepHistory;

        await repository.ExecuteDeleteAsync<AppDatabaseWork>(w => w.EndedDate < old && !w.IsOnServer && w.Kind == AppDatabaseWorkKinds.Backup, ct).ConfigureAwait(false);
    }

    public async Task ForgetAsync(int volumeId, CancellationToken ct) => await repository.ExecuteDeleteAsync<AppDatabaseWork>(w => w.VolumeId == volumeId, ct).ConfigureAwait(false);

    internal DateTimeOffset BackupDueSince(DateTimeOffset now)
    {
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).AddHours(setting.BackupHour);

        return today <= now ? today : today.AddDays(-1);
    }

    // Squid stopped while it was worked on, or before anybody took it.
    private async Task EndLostAsync(DateTimeOffset now, CancellationToken ct)
    {
        var lost = now - setting.LostAfter;

        await repository.ExecuteUpdateAsync<AppDatabaseWork>(w => w.EndedDate == null && w.CreatedDate < lost, set => set.SetProperty(w => w.EndedDate, now).SetProperty(w => w.Code, AppDatabaseProblems.Interrupted), ct).ConfigureAwait(false);
    }
}
