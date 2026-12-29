using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;

namespace Squid.Core.Services.Publishing.ServerVolumes;

/// <summary>What is known of the volumes with an app's kept files. Deployments cannot tell it: retention deletes them, and the files stay.</summary>
public interface IServerVolumeStore : IScopedDependency
{
    /// <summary>The newest first.</summary>
    Task<List<ServerVolume>> FindFilesAsync(int projectId, CancellationToken ct);

    /// <summary>These are now the volumes with this folder of the app there, the current one last. Any other that was known for the folder is gone.</summary>
    Task RecordFilesAsync(IReadOnlyList<ServerVolume> volumes, CancellationToken ct);

    /// <summary>All the app has in that folder on that server, so also the volume of the version before. The one asked for; null when the app has no such volume.</summary>
    Task<ServerVolume> ForgetFilesAsync(int projectId, int id, CancellationToken ct);
}

public sealed class ServerVolumeStore(IRepository repository, IUnitOfWork unitOfWork) : IServerVolumeStore
{
    public async Task<List<ServerVolume>> FindFilesAsync(int projectId, CancellationToken ct)
    {
        return await repository.QueryNoTracking<ServerVolume>(v => v.ProjectId == projectId && v.Kind == ServerVolumeKinds.Files).OrderByDescending(v => v.Id).ToListAsync(ct).ConfigureAwait(false);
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

    public async Task<ServerVolume> ForgetFilesAsync(int projectId, int id, CancellationToken ct)
    {
        if ((await FindFilesAsync(projectId, ct).ConfigureAwait(false)).Find(v => v.Id == id) is not { } of) return null;

        await repository.ExecuteDeleteAsync<ServerVolume>(v => v.MachineId == of.MachineId && v.ProjectId == projectId && v.EnvironmentId == of.EnvironmentId && v.Kind == ServerVolumeKinds.Files && v.Folder == of.Folder, ct).ConfigureAwait(false);

        return of;
    }
}
