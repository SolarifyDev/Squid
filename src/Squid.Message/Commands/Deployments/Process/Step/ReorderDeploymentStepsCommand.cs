using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Process.Step;

[RequiresPermission(Permission.ProcessEdit, InRunbookContext = Permission.RunbookEdit)]
[MessageSummary("Reorder the steps of a deployment process.")]
[ChangeRisk(ChangeRisk.Medium)]
public class ReorderDeploymentStepsCommand : ICommand, IRunbookProcessScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int ProcessId { get; set; }
    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }
    [ResourceScope(ResourceKind.Runbook)]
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
