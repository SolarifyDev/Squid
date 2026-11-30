using Squid.Message.Enums;

namespace Squid.Core.Services.DeploymentExecution.Exceptions;

public class EndpointCertificateNotFoundException : DeploymentTargetConfigurationException
{
    public int CertificateId { get; }

    public EndpointResourceType CertificateType { get; }

    public EndpointCertificateNotFoundException(string targetName, int certificateId, EndpointResourceType certificateType) : base(targetName, $"Deployment target '{targetName}' uses {Describe(certificateType)} {certificateId}, but that certificate no longer exists. Edit the target and select an existing certificate.")
    {
        CertificateId = certificateId;
        CertificateType = certificateType;
    }

    private static string Describe(EndpointResourceType type) => type == EndpointResourceType.ClusterCertificate ? "cluster CA certificate" : "client certificate";
}
