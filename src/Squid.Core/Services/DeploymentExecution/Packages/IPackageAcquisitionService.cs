using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution.Lifecycle;

namespace Squid.Core.Services.DeploymentExecution.Packages;

public interface IPackageAcquisitionService : IScopedDependency
{
    Task<PackageAcquisitionResult> AcquireAsync(ExternalFeed feed, string packageId, string version, int deploymentId, CancellationToken ct);

    Task<PackageAcquisitionResult> AcquireScriptPackageAsync(ExternalFeed feed, string packageId, string version, int deploymentId, CancellationToken ct)
        => AcquireAsync(feed, packageId, version, deploymentId, ct);
}

public static class PackageAcquisitionServiceExtensions
{
    /// <summary>The server-private folder that holds one sub-folder per deployment, each with the copies of the packages that deployment acquired. Scripts that run on the server must not be able to pre-create or replace anything in it, see <see cref="ServerPrivateDirectory"/>.</summary>
    public static string BuildPackageStorageRoot()
        => ServerPrivateDirectory.Resolve("squid-packages");

    public static string BuildPackageStoragePath(int deploymentId)
        => Path.Combine(BuildPackageStorageRoot(), deploymentId.ToString());
}
