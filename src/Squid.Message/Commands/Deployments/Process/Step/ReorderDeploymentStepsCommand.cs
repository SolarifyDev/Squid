using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Process.Step;

public class ReorderDeploymentStepsCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int ProcessId { get; set; }
    public int? ProjectId { get; set; }
    public int? RunbookId { get; set; }

    public List<StepOrderItem> StepOrders { get; set; } = new();
}

public class StepOrderItem
{
    [ResourceScope(ResourceKind.DeploymentStep)]
    public int StepId { get; set; }

    public int StepOrder { get; set; }
}

public class ReorderDeploymentStepsResponse : SquidResponse<List<DeploymentStepDto>>
{
}
