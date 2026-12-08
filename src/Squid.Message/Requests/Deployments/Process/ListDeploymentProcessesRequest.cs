using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Process;

/// <summary>One page of the request space's deployment processes with their steps, optionally of one project, narrowed to the caller's scope.</summary>
[RequiresPermission(Permission.ProcessView)]
[MessageSummary("List the deployment processes of the current space.")]
public class ListDeploymentProcessesRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }
}

public class ListDeploymentProcessesResponse : SquidResponse<PagedResult<DeploymentProcessDto>>
{
}
