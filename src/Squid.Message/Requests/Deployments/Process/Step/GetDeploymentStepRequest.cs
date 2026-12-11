using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Process.Step;

[RequiresPermission(Permission.ProcessView)]
[MessageSummary("Get a step of a deployment process.")]
public class GetDeploymentStepRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentStep)]
    public int Id { get; set; }

    /// <summary>The process the step is read under (the canonical route's <c>{processId}</c>); a step of another process is not found. The legacy read names none.</summary>
    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int? ProcessId { get; set; }
}

public class GetDeploymentStepResponse : SquidResponse<DeploymentStepDto>
{
}
