using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Certificate;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Certificate;

[RequiresPermission(Permission.AccountEdit)]
[MessageSummary("Replace the data of a certificate with a new certificate.")]
[ChangeRisk(ChangeRisk.High)]
public class ReplaceCertificateCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Certificate)]
    public int Id { get; set; }
    [SecretField] public string CertificateData { get; set; }
    [SecretField] public string Password { get; set; }
}

public class ReplaceCertificateResponse : SquidResponse<ReplaceCertificateResponseData>
{
}

public class ReplaceCertificateResponseData
{
    public CertificateDto Certificate { get; set; }
}
