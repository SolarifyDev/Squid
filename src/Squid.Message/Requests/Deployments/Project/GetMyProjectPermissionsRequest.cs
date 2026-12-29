using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Project;

[RequiresPermission(Permission.ProjectView)]
[MessageSummary("Get what the caller may do with a project, and in which environments.")]
public class GetMyProjectPermissionsRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class GetMyProjectPermissionsResponse : SquidResponse<MyProjectPermissionsDto>
{
}
