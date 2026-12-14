using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Process.Step;

/// <summary>One page of a deployment process's steps, in step order.</summary>
[RequiresPermission(Permission.ProcessView, InRunbookContext = Permission.RunbookView)]
[MessageSummary("List the steps of a deployment process.")]
public class ListDeploymentStepsRequest : PagedRequest, IRequest, IRunbookProcessScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int ProcessId { get; set; }

    [ResourceScope(ResourceKind.Runbook)]
    public int? RunbookId { get; set; }
}

public class ListDeploymentStepsResponse : SquidResponse<PagedResult<DeploymentStepDto>>
{
}
