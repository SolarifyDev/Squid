using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Project;

/// <summary>One page of everybody who can see the project, by name, with every role that lets them.</summary>
[RequiresPermission(Permission.ProjectAccessEdit)]
[MessageSummary("List who can see a project and why.")]
public class ListProjectPeopleRequest : ProjectPeoplePagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [FromRouteValue("id")]
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class ListProjectPeopleResponse : SquidResponse<PagedResult<ProjectPersonDto>>
{
}
