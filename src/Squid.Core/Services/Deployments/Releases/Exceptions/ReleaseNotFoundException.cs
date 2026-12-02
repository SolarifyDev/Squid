using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Releases.Exceptions;

public sealed class ReleaseNotFoundException : InvalidOperationException, IResourceNotFoundException
{
    public int ReleaseId { get; }

    public ReleaseNotFoundException(int releaseId) : base($"Release {releaseId} not found")
    {
        ReleaseId = releaseId;
    }
}
