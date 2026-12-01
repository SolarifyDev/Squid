using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Certificate;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Certificate;

[RequiresPermission(Permission.AccountEdit)]
[SpaceLevelResource("accounts and certificates are space-level infrastructure")]
public class UpdateCertificateCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    public int Id { get; set; }
    public string Name { get; set; }
    public string Notes { get; set; }
    [ResourceScopeExempt("the environments the account or certificate may be used in; it is managed at space level")]
    public List<int> EnvironmentIds { get; set; }
}

public class UpdateCertificateResponse : SquidResponse<UpdateCertificateResponseData>
{
}

public class UpdateCertificateResponseData
{
    public CertificateDto Certificate { get; set; }
}
