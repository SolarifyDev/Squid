using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Process;

[RequiresPermission(Permission.ProcessEdit)]
[MessageSummary("Update a deployment process.")]
[ChangeRisk(ChangeRisk.Medium)]
public class UpdateDeploymentProcessCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int Id { get; set; }
    
    public string Name { get; set; }
    
    public string Description { get; set; }
    
    public string LastModifiedBy { get; set; }
}

public class UpdateDeploymentProcessResponse : SquidResponse<UpdateDeploymentProcessResponseData>
{
}

public class UpdateDeploymentProcessResponseData
{
    public DeploymentProcessDto DeploymentProcess { get; set; }
}
