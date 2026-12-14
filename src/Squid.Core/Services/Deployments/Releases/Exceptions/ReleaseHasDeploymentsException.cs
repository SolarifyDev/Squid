using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Releases.Exceptions;

public sealed class ReleaseHasDeploymentsException(int releaseId)
    : InvalidOperationException($"Cannot delete release {releaseId}: it has deployments. Remove its deployment history first."), IResourceConflictException
{
    public int ReleaseId { get; } = releaseId;
}