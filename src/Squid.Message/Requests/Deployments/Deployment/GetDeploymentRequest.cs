using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Deployment;

[RequiresPermission(Permission.DeploymentView, ThroughRoleOnly = true)]
[MessageSummary("Get a deployment.")]
public class GetDeploymentRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Deployment)]
    public int Id { get; set; }

    public bool? Verbose { get; set; }

    public int? Tail { get; set; }
}

public class GetDeploymentResponse : SquidResponse<GetDeploymentResponseData>;

public class GetDeploymentResponseData
{
    public DeploymentDto Deployment { get; set; }

    public ServerTaskDetailsDto TaskDetails { get; set; }
}
