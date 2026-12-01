using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Certificate;

[RequiresPermission(Permission.AccountDelete)]
[SpaceLevelResource("accounts and certificates are space-level infrastructure")]
public class DeleteCertificatesCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [FromRouteValue("id")]
    public List<int> Ids { get; set; }
}

public class DeleteCertificatesResponse : SquidResponse<DeleteCertificatesResponseData>
{
}

public class DeleteCertificatesResponseData : IReportsFailedIds
{
    public List<int> FailIds { get; set; }
}
