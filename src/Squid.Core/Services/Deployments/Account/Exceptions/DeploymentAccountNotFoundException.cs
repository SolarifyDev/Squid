using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Account.Exceptions;

/// <summary>Thrown when an account id does not name an account in the request's space. Mapped to HTTP 404.</summary>
public sealed class DeploymentAccountNotFoundException(int accountId) : InvalidOperationException($"Account {accountId} was not found in this space"), IResourceNotFoundException
{
    public int AccountId { get; } = accountId;
}
