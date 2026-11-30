using Squid.Core.Services.Deployments.ServerTask;

namespace Squid.Core.Services.DeploymentExecution.Packages.Cleanup;

/// <summary>One deployment's acquisition folder, as the sweep sees it: the deployment id is the folder's name.</summary>
public sealed record AcquiredPackageFolder(int DeploymentId, string Path, DateTimeOffset LastWriteTime);

/// <summary>
/// The one definition of which leftover acquisition folders a sweep removes. A folder goes when its deployment has ended (its task is in a terminal state) or no longer
/// exists, and only once it has not been written to for <see cref="MinimumAge"/>: an id that a deployment of another database on the same host reuses, or a row that
/// is not visible yet, must never cost a running deployment its package.
/// </summary>
public static class AcquiredPackageSweep
{
    public static readonly TimeSpan MinimumAge = TimeSpan.FromHours(1);

    public static List<AcquiredPackageFolder> SelectRemovable(IEnumerable<AcquiredPackageFolder> folders, IReadOnlyDictionary<int, string> taskStateByDeployment, DateTimeOffset now)
    {
        return folders.Where(f => IsOldEnough(f, now) && HasEnded(f, taskStateByDeployment)).ToList();
    }

    private static bool IsOldEnough(AcquiredPackageFolder folder, DateTimeOffset now) => now - folder.LastWriteTime >= MinimumAge;

    private static bool HasEnded(AcquiredPackageFolder folder, IReadOnlyDictionary<int, string> taskStateByDeployment)
    {
        return !taskStateByDeployment.TryGetValue(folder.DeploymentId, out var state) || state == null || TaskState.IsTerminal(state);
    }
}
