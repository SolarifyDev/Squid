using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Project;

[RequiresPermission(Permission.ProjectAccessEdit)]
[MessageSummary("Get the roles the caller may give on a project, and in which environments.")]
public class GetAvailableProjectRolesRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class GetAvailableProjectRolesResponse : SquidResponse<GetAvailableProjectRolesResponseData>
{
}

public class GetAvailableProjectRolesResponseData
{
    /// <summary>None when the caller decides who gets in for some environments only: giving a role is about the whole project.</summary>
    public List<AvailableProjectRoleDto> Roles { get; set; } = [];
}
