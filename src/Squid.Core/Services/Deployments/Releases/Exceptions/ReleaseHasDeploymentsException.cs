using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Releases.Exceptions;

public sealed class ReleaseHasDeploymentsException(int releaseId)
    : InvalidOperationException($"Cannot delete release {releaseId}: it has deployments. Releases with deployment history cannot be deleted manually."), IResourceConflictException
{
    public int ReleaseId { get; } = releaseId;
}