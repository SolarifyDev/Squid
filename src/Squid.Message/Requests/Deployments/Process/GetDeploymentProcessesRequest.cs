using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Process;

[RequiresPermission(Permission.ProcessView)]
[MessageSummary("List the deployment processes of the current space.")]
public class GetDeploymentProcessesRequest : IPaginatedRequest, ISpaceScoped
{
    public int PageIndex { get; set; } = 1;

    public int PageSize { get; set; } = 20;

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
}

public class GetDeploymentProcessesResponse : SquidResponse<GetDeploymentProcessesResponseData>
{
}

public class GetDeploymentProcessesResponseData
{
    public int Count { get; set; }
    
    public List<DeploymentProcessDto> DeploymentProcesses { get; set; } = new List<DeploymentProcessDto>();
}
