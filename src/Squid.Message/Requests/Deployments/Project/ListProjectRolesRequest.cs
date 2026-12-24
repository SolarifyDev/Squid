using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Project;

/// <summary>One page of the roles people and teams hold on this project alone, in the order they were given. What reaches the project through its space, its group or several projects is not among them.</summary>
[RequiresPermission(Permission.ProjectAccessEdit)]
[MessageSummary("List the roles people and teams hold on a project.")]
public class ListProjectRolesRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [FromRouteValue("id")]
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class ListProjectRolesResponse : SquidResponse<PagedResult<ProjectRoleDto>>
{
}
