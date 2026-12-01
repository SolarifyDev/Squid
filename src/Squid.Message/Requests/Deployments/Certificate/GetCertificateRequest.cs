using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Certificate;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Certificate;

/// <summary>One certificate of the request space, without its data or password; a certificate of another space, or none, is not found.</summary>
[RequiresPermission(Permission.AccountView)]
[SpaceLevelResource("accounts and certificates are space-level infrastructure")]
public class GetCertificateRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public int Id { get; set; }
}

public class GetCertificateResponse : SquidResponse<CertificateDto>
{
}
