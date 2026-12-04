using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Certificate;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Certificate;

[RequiresPermission(Permission.AccountCreate)]
[SpaceLevelResource("accounts and certificates are space-level infrastructure")]
[MessageSummary("Upload a certificate to the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class CreateCertificateCommand : ICommand, ISpaceScoped
{
    public string Name { get; set; }
    public string Notes { get; set; }
    [ResourceScopeExempt("the environments the account or certificate may be used in; it is managed at space level")]
    public List<int> EnvironmentIds { get; set; }
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    // Import mode — provide CertificateData (base64 PFX/PEM/DER)
    [SecretField] public string CertificateData { get; set; }
    [SecretField] public string Password { get; set; }

    // Generate mode — when CertificateData is null, generate self-signed
    public string CommonName { get; set; }
    public CertificateKeyType KeyType { get; set; } = CertificateKeyType.RSA2048;
    public int ValidityDays { get; set; } = 365;
    public List<string> SubjectAlternativeNames { get; set; }
}

public class CreateCertificateResponse : SquidResponse<CreateCertificateResponseData>
{
}

public class CreateCertificateResponseData
{
    public CertificateDto Certificate { get; set; }
}
