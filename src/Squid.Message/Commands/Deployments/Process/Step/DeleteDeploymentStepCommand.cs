using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Process.Step;

[RequiresPermission(Permission.ProcessEdit, InRunbookContext = Permission.RunbookEdit)]
public class DeleteDeploymentStepCommand : ICommand, IRunbookProcessScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentStep)]
    public List<int> Ids { get; set; } = new List<int>();
    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }
    public int? RunbookId { get; set; }
}

public class DeleteDeploymentStepResponse : SquidResponse<DeleteDeploymentStepResponseData>
{
}

public class DeleteDeploymentStepResponseData
{
    public List<int> FailIds { get; set; } = new List<int>();
}
