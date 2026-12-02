using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Project;

/// <summary>One page of the request space's projects, narrowed to the caller's scope, optionally to those whose name or slug contains <see cref="Keyword"/>.</summary>
[RequiresPermission(Permission.ProjectView)]
[SpaceLevelResource("list; results are narrowed to the caller's scope by the list query")]
[MessageSummary("List the projects of the current space.")]
public class ListProjectsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public string Keyword { get; set; }
}

public class ListProjectsResponse : SquidResponse<PagedResult<ProjectDto>>
{
}
