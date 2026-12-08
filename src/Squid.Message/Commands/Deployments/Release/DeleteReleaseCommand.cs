using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Release;

[RequiresPermission(Permission.ReleaseDelete)]
[MessageSummary("Delete a release.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteReleaseCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Release)]
    public int ReleaseId { get; set; }
}

public class DeleteReleaseResponse : SquidResponse
{
}
