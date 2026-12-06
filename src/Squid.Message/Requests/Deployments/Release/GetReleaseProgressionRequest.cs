using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Release;

[RequiresPermission(Permission.ReleaseView)]
[MessageSummary("Get a release's progress through its lifecycle.")]
public class GetReleaseProgressionRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Release)]
    [FromRouteValue("id")]
    public int ReleaseId { get; set; }
}

public class GetReleaseProgressionResponse : SquidResponse<ReleaseLifecycleProgressionDto>
{
}
