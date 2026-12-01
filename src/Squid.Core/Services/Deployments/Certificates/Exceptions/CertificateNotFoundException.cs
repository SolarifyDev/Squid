using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Certificates.Exceptions;

/// <summary>
/// Thrown when a certificate id names no certificate (for a read, none of the request's space). Not named by the <c>GlobalExceptionFilter</c>, so legacy routes
/// answer it with code 500 and this message as they always have; canonical routes answer it with 404.
/// </summary>
public sealed class CertificateNotFoundException(int certificateId) : Exception("Certificate not found"), IResourceNotFoundException
{
    public int CertificateId { get; } = certificateId;
}
