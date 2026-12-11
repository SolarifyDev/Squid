using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Environment;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Environment;

/// <summary>One page of the request space's environments, narrowed to the caller's scope.</summary>
[RequiresPermission(Permission.EnvironmentView)]
[SpaceLevelResource("list; results are narrowed to the caller's scope by the list query")]
[MessageSummary("List the environments of the current space.")]
public class ListEnvironmentsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListEnvironmentsResponse : SquidResponse<PagedResult<EnvironmentDto>>
{
}
