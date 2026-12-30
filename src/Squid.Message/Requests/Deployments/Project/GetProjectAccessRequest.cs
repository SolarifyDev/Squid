using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Project;

[RequiresPermission(Permission.ProjectView, ThroughRoleOnly = true)]
[MessageSummary("Get who a project is open to.")]
public class GetProjectAccessRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class GetProjectAccessResponse : SquidResponse<ProjectAccessDto>
{
}
