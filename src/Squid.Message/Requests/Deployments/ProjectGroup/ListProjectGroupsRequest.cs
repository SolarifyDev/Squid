using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ProjectGroup;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.ProjectGroup;

/// <summary>One page of the request space's project groups, narrowed to the caller's scope.</summary>
[RequiresPermission(Permission.ProjectView)]
[SpaceLevelResource("list; results are narrowed to the caller's scope by the list query")]
[MessageSummary("List the project groups of the current space.")]
public class ListProjectGroupsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListProjectGroupsResponse : SquidResponse<PagedResult<ProjectGroupDto>>
{
}
