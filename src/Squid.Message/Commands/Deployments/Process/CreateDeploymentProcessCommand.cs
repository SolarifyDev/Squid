using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Process;

[RequiresPermission(Permission.ProcessEdit)]
[MessageSummary("Create a deployment process.")]
[ChangeRisk(ChangeRisk.Medium)]
public class CreateDeploymentProcessCommand : ICommand, ISpaceScoped
{
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
    
    public string Name { get; set; }
    
    public string Description { get; set; }
    
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    
    public string CreatedBy { get; set; }
}

public class CreateDeploymentProcessResponse : SquidResponse<CreateDeploymentProcessResponseData>
{
}

public class CreateDeploymentProcessResponseData
{
    public DeploymentProcessDto DeploymentProcess { get; set; }
}
