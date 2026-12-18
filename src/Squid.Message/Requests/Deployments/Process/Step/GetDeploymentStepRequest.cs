using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Process.Step;

[RequiresPermission(Permission.ProcessView, InRunbookContext = Permission.RunbookView)]
[MessageSummary("Get a step of a deployment process.")]
public class GetDeploymentStepRequest : IRequest, IRunbookProcessScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentStep)]
    public int Id { get; set; }

    /// <summary>The process the step is read under (the canonical route's <c>{processId}</c>); a step of another process is not found. The legacy read names none.</summary>
    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int? ProcessId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }
    [ResourceScope(ResourceKind.Runbook)]
    public int? RunbookId { get; set; }
}

public class GetDeploymentStepResponse : SquidResponse<DeploymentStepDto>
{
}
