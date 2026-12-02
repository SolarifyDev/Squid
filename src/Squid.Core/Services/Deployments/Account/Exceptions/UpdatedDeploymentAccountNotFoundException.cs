using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Account.Exceptions;

/// <summary>
/// Thrown when an update names an account that does not exist. Kept apart from <see cref="DeploymentAccountNotFoundException"/> because the
/// update has always answered legacy routes with code 500 and this message; canonical routes answer it with 404.
/// </summary>
public sealed class UpdatedDeploymentAccountNotFoundException(int accountId) : Exception("DeploymentAccount not found"), IResourceNotFoundException
{
    public int AccountId { get; } = accountId;
}
