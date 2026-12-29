using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Publishing.ServerVolumes;

/// <summary>What is known of the volumes with an app's kept files and its databases. Deployments cannot tell it: retention deletes them, and the files stay.</summary>
public interface IServerVolumeStore : IScopedDependency
{
    /// <summary>The newest first.</summary>
    Task<List<ServerVolume>> FindFilesAsync(int projectId, CancellationToken ct);

    /// <summary>Of the apps of the space whose project is gone, the newest first.</summary>
    Task<List<ServerVolume>> FindFilesOfDeletedAppsAsync(int spaceId, CancellationToken ct);

    /// <summary>These are now the volumes with this folder of the app there, the current one last. Any other that was known for the folder is gone.</summary>
    Task RecordFilesAsync(IReadOnlyList<ServerVolume> volumes, CancellationToken ct);

    /// <summary>All the app has in that folder on that server, so also the volume of the version before. The one asked for; null when the app has no such volume.</summary>
    Task<ServerVolume> ForgetFilesAsync(int projectId, int id, CancellationToken ct);

    /// <summary>The databases of the app in every environment, the newest first.</summary>
    Task<List<ServerVolume>> FindDatabasesAsync(int projectId, CancellationToken ct);

    /// <summary>Of the apps of the space whose project is gone, the newest first. Only those that were made.</summary>
    Task<List<ServerVolume>> FindDatabasesOfDeletedAppsAsync(int spaceId, CancellationToken ct);

    Task<ServerVolume> FindAsync(int id, CancellationToken ct);

    /// <summary>Written down before the run that may make it. Nothing changes when it is known there already.</summary>
    Task ExpectDatabaseAsync(ServerVolume volume, CancellationToken ct);

    /// <summary>The server reported it, so from now on it has to be there.</summary>
    Task RecordDatabaseAsync(int machineId, string volume, int version, CancellationToken ct);

    /// <summary>It does not have to be there any more. What is known of it stays, for its backups may be there still, and so may it be after all. False when the app has no such database.</summary>
    Task<bool> ForgetDatabaseAsync(int projectId, int id, CancellationToken ct);

    /// <summary>Only this one, which is gone from its server.</summary>
    Task RemoveAsync(int id, CancellationToken ct);
}

public sealed class ServerVolumeStore(IRepository repository, IUnitOfWork unitOfWork) : IServerVolumeStore
{
    public async Task<List<ServerVolume>> FindFilesAsync(int projectId, CancellationToken ct)
    {
        return await repository.QueryNoTracking<ServerVolume>(v => v.ProjectId == projectId && v.Kind == ServerVolumeKinds.Files).OrderByDescending(v => v.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    public Task<List<ServerVolume>> FindFilesOfDeletedAppsAsync(int spaceId, CancellationToken ct) => FindOfDeletedAppsAsync(spaceId, ServerVolumeKinds.Files, ct);

    public Task<List<ServerVolume>> FindDatabasesOfDeletedAppsAsync(int spaceId, CancellationToken ct) => FindOfDeletedAppsAsync(spaceId, ServerVolumeKinds.Database, ct);

    private async Task<List<ServerVolume>> FindOfDeletedAppsAsync(int spaceId, string kind, CancellationToken ct)
    {
        var projects = repository.QueryNoTracking<Project>();

        return await repository.QueryNoTracking<ServerVolume>(v => v.SpaceId == spaceId && v.Kind == kind && v.IsMade && !projects.Any(p => p.Id == v.ProjectId)).OrderByDescending(v => v.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    // First the new ones, then the old ones go: whatever happens in between, there is never none.
    public async Task RecordFilesAsync(IReadOnlyList<ServerVolume> volumes, CancellationToken ct)
    {
        var of = volumes[^1];
        var names = volumes.Select(v => v.Volume).ToList();
        var known = await repository.QueryNoTracking<ServerVolume>(v => v.MachineId == of.MachineId && names.Contains(v.Volume)).Select(v => v.Volume).ToListAsync(ct).ConfigureAwait(false);

        foreach (var volume in volumes.Where(v => !known.Contains(v.Volume)))
        {
            await repository.InsertAsync(volume, ct).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await repository.ExecuteDeleteAsync<ServerVolume>(v => v.MachineId == of.MachineId && v.ProjectId == of.ProjectId && v.EnvironmentId == of.EnvironmentId && v.Kind == ServerVolumeKinds.Files && v.Folder == of.Folder && !names.Contains(v.Volume), ct).ConfigureAwait(false);
    }

    public async Task<List<ServerVolume>> FindDatabasesAsync(int projectId, CancellationToken ct)
    {
        return await repository.QueryNoTracking<ServerVolume>(v => v.ProjectId == projectId && v.Kind == ServerVolumeKinds.Database).OrderByDescending(v => v.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    public Task<ServerVolume> FindAsync(int id, CancellationToken ct) => repository.QueryNoTracking<ServerVolume>(v => v.Id == id).FirstOrDefaultAsync(ct);

    public async Task ExpectDatabaseAsync(ServerVolume volume, CancellationToken ct)
    {
        if (await repository.QueryNoTracking<ServerVolume>(v => v.MachineId == volume.MachineId && v.Volume == volume.Volume).AnyAsync(ct).ConfigureAwait(false)) return;

        await repository.InsertAsync(volume, ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task RecordDatabaseAsync(int machineId, string volume, int version, CancellationToken ct)
    {
        await repository.ExecuteUpdateAsync<ServerVolume>(v => v.MachineId == machineId && v.Volume == volume && v.Kind == ServerVolumeKinds.Database, set => set.SetProperty(v => v.IsMade, true).SetProperty(v => v.Version, version), ct).ConfigureAwait(false);
    }

    public async Task<bool> ForgetDatabaseAsync(int projectId, int id, CancellationToken ct)
    {
        return await repository.ExecuteUpdateAsync<ServerVolume>(v => v.Id == id && v.ProjectId == projectId && v.Kind == ServerVolumeKinds.Database && v.IsMade, set => set.SetProperty(v => v.IsMade, false), ct).ConfigureAwait(false) > 0;
    }

    public async Task RemoveAsync(int id, CancellationToken ct) => await repository.ExecuteDeleteAsync<ServerVolume>(v => v.Id == id, ct).ConfigureAwait(false);

    public async Task<ServerVolume> ForgetFilesAsync(int projectId, int id, CancellationToken ct)
    {
        if ((await FindFilesAsync(projectId, ct).ConfigureAwait(false)).Find(v => v.Id == id) is not { } of) return null;

        await repository.ExecuteDeleteAsync<ServerVolume>(v => v.MachineId == of.MachineId && v.ProjectId == projectId && v.EnvironmentId == of.EnvironmentId && v.Kind == ServerVolumeKinds.Files && v.Folder == of.Folder, ct).ConfigureAwait(false);

        return of;
    }
}
