using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Project;

/// <summary>One page of everybody for whom another setting of who the project is open to would change something, by name. Nothing is changed.</summary>
[RequiresPermission(Permission.ProjectAccessEdit)]
[MessageSummary("List who would gain or lose access to a project if it were private, open or followed its space.")]
public class ListProjectAccessChangesRequest : ProjectPeoplePagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [FromRouteValue("id")]
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    /// <summary>The setting to compare with the one the project has.</summary>
    public ProjectAccess? Access { get; set; }
}

public class ListProjectAccessChangesResponse : SquidResponse<PagedResult<ProjectAccessChangeDto>>
{
}
