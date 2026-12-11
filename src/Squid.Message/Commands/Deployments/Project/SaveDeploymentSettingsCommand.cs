using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Project;

[RequiresPermission(Permission.ProjectEdit)]
[MessageSummary("Save the deployment settings of a project.")]
[ChangeRisk(ChangeRisk.Medium)]
public class SaveDeploymentSettingsCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
    public DeploymentSettingsDto DeploymentSettings { get; set; } = new();
}

public class SaveDeploymentSettingsResponse : SquidResponse<DeploymentSettingsDto>
{
}
