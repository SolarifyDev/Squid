using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Certificate;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Certificate;

/// <summary>One page of the request space's certificates, archived ones included as on the legacy list. No certificate data or password is returned.</summary>
[RequiresPermission(Permission.AccountView)]
[SpaceLevelResource("accounts and certificates are space-level infrastructure")]
[MessageSummary("List the certificates of the current space.")]
public class ListCertificatesRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListCertificatesResponse : SquidResponse<PagedResult<CertificateDto>>
{
}
