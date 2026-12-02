using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.Deployments.Usage;
using Squid.Message.Models.Deployments.Usage;

namespace Squid.Core.Services.Deployments.Certificates.Exceptions;

/// <summary>Thrown when a delete would remove a certificate that a target or variable still uses. Mapped to HTTP 409.</summary>
public sealed class CertificateInUseException(IReadOnlyList<ResourceUsage> usages) : InvalidOperationException(ResourceInUseMessage.Build("Certificate", usages)), IResourceConflictException
{
    public IReadOnlyList<ResourceUsage> Usages { get; } = usages;
}
