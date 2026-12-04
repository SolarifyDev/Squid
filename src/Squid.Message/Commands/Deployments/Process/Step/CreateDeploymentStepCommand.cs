using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Process.Step;

[RequiresPermission(Permission.ProcessEdit)]
[MessageSummary("Add a step to a deployment process.")]
[ChangeRisk(ChangeRisk.Medium)]
[SeeAlso(StepTypeHints.DescribeActions)]
public class CreateDeploymentStepCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int ProcessId { get; set; }

    public CreateOrUpdateDeploymentStepModel Step { get; set; }
}

public class CreateDeploymentStepResponse : SquidResponse<DeploymentStepDto>
{
}

