using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Lifecycle;

namespace Squid.Core.Services.DeploymentExecution.Packages;

public interface IPackageAcquisitionService : IScopedDependency
{
    Task<PackageAcquisitionResult> AcquireAsync(ExternalFeed feed, string packageId, string version, int deploymentId, CancellationToken ct);
}

public static class PackageAcquisitionServiceExtensions
{
    /// <summary>The folder that holds one sub-folder per deployment, each with the copies of the packages that deployment acquired.</summary>
    public static string BuildPackageStorageRoot()
        => Path.Combine(Path.GetTempPath(), "squid-packages");

    public static string BuildPackageStoragePath(int deploymentId)
        => Path.Combine(BuildPackageStorageRoot(), deploymentId.ToString());
}
