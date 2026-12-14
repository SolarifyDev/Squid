using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Process.Step;

[RequiresPermission(Permission.ProcessView, InRunbookContext = Permission.RunbookView)]
[MessageSummary("List the steps of a deployment process.")]
public class GetDeploymentStepsRequest : IPaginatedRequest, IRunbookProcessScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int ProcessId { get; set; }
    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }
    [ResourceScope(ResourceKind.Runbook)]
    public int? RunbookId { get; set; }

    public int PageIndex { get; set; } = 1;

    public int PageSize { get; set; } = 20;

    public string Keyword { get; set; }
}

public class GetDeploymentStepsResponse : SquidResponse<GetDeploymentStepsResponseData>
{
}

public class GetDeploymentStepsResponseData
{
    public int Count { get; set; }

    public List<DeploymentStepDto> Steps { get; set; }
}
