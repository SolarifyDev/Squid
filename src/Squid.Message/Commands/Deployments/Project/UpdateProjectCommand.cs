using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Project;

[RequiresPermission(Permission.ProjectEdit)]
[MessageSummary("Update a project.")]
[ChangeRisk(ChangeRisk.Medium)]
public class UpdateProjectCommand : ICommand, ISpaceAssignable
{
    [ResourceScope(ResourceKind.Project)]
    public int Id { get; set; }
    public CreateOrUpdateProjectModel Project { get; set; }
    int? ISpaceScoped.SpaceId => Project?.SpaceId;
    void ISpaceAssignable.AssignSpace(int spaceId) { if (Project != null) Project.SpaceId = spaceId; }
}

public class UpdateProjectResponse : SquidResponse<ProjectDto>
{
}

