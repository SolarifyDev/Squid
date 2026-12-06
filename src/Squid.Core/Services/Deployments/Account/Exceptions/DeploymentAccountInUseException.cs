using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.Deployments.Usage;
using Squid.Message.Models.Deployments.Usage;

namespace Squid.Core.Services.Deployments.Account.Exceptions;

/// <summary>Thrown when a delete would remove an account that something still uses. Mapped to HTTP 409.</summary>
public sealed class DeploymentAccountInUseException(IReadOnlyList<ResourceUsage> usages) : InvalidOperationException(ResourceInUseMessage.Build("Account", usages)), IResourceConflictException
{
    public IReadOnlyList<ResourceUsage> Usages { get; } = usages;
}
