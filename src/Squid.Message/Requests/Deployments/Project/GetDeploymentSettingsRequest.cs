using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Project;

[RequiresPermission(Permission.ProjectView, ThroughRoleOnly = true)]
[MessageSummary("Get the deployment settings of a project.")]
public class GetDeploymentSettingsRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class GetDeploymentSettingsResponse : SquidResponse<DeploymentSettingsDto>
{
}
