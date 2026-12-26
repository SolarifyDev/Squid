using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Process;

[RequiresPermission(Permission.ProcessView, InRunbookContext = Permission.RunbookView)]
[MessageSummary("Get a deployment process.")]
public class GetDeploymentProcessRequest : IRequest, IRunbookProcessScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int Id { get; set; }
    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }
    [ResourceScope(ResourceKind.Runbook)]
    public int? RunbookId { get; set; }
}

public class GetDeploymentProcessResponse : SquidResponse<GetDeploymentProcessResponseData>
{
}

public class GetDeploymentProcessResponseData
{
    public DeploymentProcessDto DeploymentProcess { get; set; }
}
