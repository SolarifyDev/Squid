using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Process.Step;

/// <summary>Replaces the order of a deployment process's steps; <see cref="StepOrders"/> names every step of the process exactly once.</summary>
[RequiresPermission(Permission.ProcessEdit, InRunbookContext = Permission.RunbookEdit)]
[MessageSummary("Set the order of every step in a deployment process.")]
[ChangeRisk(ChangeRisk.Medium)]
public class UpdateDeploymentStepOrderCommand : ICommand, IRunbookProcessScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int ProcessId { get; set; }

    [ResourceScope(ResourceKind.Runbook)]
    public int? RunbookId { get; set; }

    public List<StepOrderItem> StepOrders { get; set; } = new();
}

public class UpdateDeploymentStepOrderResponse : SquidResponse<UpdateDeploymentStepOrderResponseData>
{
}

/// <summary>The process's steps in their new order.</summary>
public class UpdateDeploymentStepOrderResponseData
{
    public List<DeploymentStepDto> Steps { get; set; } = new();
}
