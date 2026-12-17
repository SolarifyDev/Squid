using Squid.Core.Services.DeploymentExecution.Exceptions;

namespace Squid.Core.Services.Deployments.Deployments.Exceptions;

/// <summary>The caller named the version it means (<c>releaseVersion</c>) and the release it gave is another version. A deployment validation failure: the deployment is not created.</summary>
public sealed class ReleaseVersionMismatchException(int releaseId, string requestedVersion, string message) : DeploymentValidationException(message)
{
    public int ReleaseId { get; } = releaseId;

    public string RequestedVersion { get; } = requestedVersion;
}
