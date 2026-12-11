using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ProjectGroup;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.ProjectGroup;

/// <summary>One project group of the request space; a group of another space, or none, is not found.</summary>
[RequiresPermission(Permission.ProjectView)]
[MessageSummary("Get a project group of the current space.")]
public class GetProjectGroupRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.ProjectGroup)]
    public int Id { get; set; }
}

public class GetProjectGroupResponse : SquidResponse<ProjectGroupDto>
{
}
