using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.DeploymentExecution.Packages.Cleanup;

/// <summary>
/// Removes the server's working copies of acquired packages (<c>squid-packages/{deploymentId}</c>) once nothing needs them. The stored packages in feeds and package
/// stores are never touched: only the per-deployment copies made by <see cref="IPackageAcquisitionService"/>.
/// </summary>
public interface IAcquiredPackageCleaner : IScopedDependency
{
    /// <summary>Deletes the copies this run acquired, then the deployment's folder when nothing else is left in it.</summary>
    void RemoveCopies(int deploymentId, IEnumerable<PackageAcquisitionResult> acquired);

    /// <summary>Deletes the folders of deployments that have ended (see <see cref="AcquiredPackageSweep"/>) and says how many it removed.</summary>
    Task<int> SweepEndedAsync(CancellationToken ct);
}

public sealed class AcquiredPackageCleaner(IRepository repository, string root = null, TimeProvider time = null) : IAcquiredPackageCleaner
{
    private string Root => root ?? PackageAcquisitionServiceExtensions.BuildPackageStorageRoot();

    public void RemoveCopies(int deploymentId, IEnumerable<PackageAcquisitionResult> acquired)
    {
        var deploymentFolder = Path.Combine(Root, deploymentId.ToString());

        foreach (var hashFolder in HashFoldersOf(deploymentFolder, acquired))
            TryDelete(hashFolder);

        if (IsEmptyFolder(deploymentFolder)) TryDelete(deploymentFolder);
    }

    public async Task<int> SweepEndedAsync(CancellationToken ct)
    {
        var folders = ListDeploymentFolders();

        if (folders.Count == 0) return 0;

        var states = await LoadTaskStatesAsync(folders.Select(f => f.DeploymentId).ToList(), ct).ConfigureAwait(false);
        var removable = AcquiredPackageSweep.SelectRemovable(folders, states, (time ?? TimeProvider.System).GetUtcNow());

        return removable.Count(f => TryDelete(f.Path));
    }

    // Each copy sits in a folder named by its hash inside the deployment's folder (see PackageAcquisitionService). Only those folders are removed, never a path
    // outside the deployment's folder.
    private static IEnumerable<string> HashFoldersOf(string deploymentFolder, IEnumerable<PackageAcquisitionResult> acquired)
    {
        var parent = Path.GetFullPath(deploymentFolder);

        return acquired.Where(a => !string.IsNullOrEmpty(a?.LocalPath)).Select(a => Path.GetDirectoryName(Path.GetFullPath(a.LocalPath))).Where(folder => string.Equals(Path.GetDirectoryName(folder), parent, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal);
    }

    private List<AcquiredPackageFolder> ListDeploymentFolders()
    {
        if (!Directory.Exists(Root)) return [];

        return Directory.EnumerateDirectories(Root).Select(ToFolder).Where(f => f != null).ToList();
    }

    // A folder whose name is not a deployment id is not one of ours and is left alone.
    private static AcquiredPackageFolder ToFolder(string path)
    {
        if (!int.TryParse(Path.GetFileName(path), out var deploymentId)) return null;

        return new AcquiredPackageFolder(deploymentId, path, new DateTimeOffset(Directory.GetLastWriteTimeUtc(path), TimeSpan.Zero));
    }

    private async Task<Dictionary<int, string>> LoadTaskStatesAsync(List<int> deploymentIds, CancellationToken ct)
    {
        var rows = await (from d in repository.QueryNoTracking<Deployment>(d => deploymentIds.Contains(d.Id))
                          join t in repository.QueryNoTracking<ServerTask>() on d.TaskId equals t.Id
                          select new { d.Id, t.State }).ToListAsync(ct).ConfigureAwait(false);

        return rows.ToDictionary(r => r.Id, r => r.State);
    }

    private static bool IsEmptyFolder(string path) => Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any();

    // A copy that cannot be removed now (a file still open, a permission) is only wasted space: the next sweep tries again.
    private static bool TryDelete(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return false;

            Directory.Delete(path, recursive: true);

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "[Deploy] Could not remove acquired package folder {Path}, a later sweep will retry", path);

            return false;
        }
    }
}
