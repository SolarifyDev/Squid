using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Releases.Exceptions;

public sealed class ReleaseHasDeploymentsException(int releaseId, string reason = null)
    : InvalidOperationException(reason ?? $"Cannot delete release {releaseId}: it has deployments. Releases with deployment history cannot be deleted manually without explicit confirmation."), IResourceConflictException
{
    public int ReleaseId { get; } = releaseId;
}