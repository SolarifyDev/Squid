using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Project;

[RequiresPermission(Permission.ProjectCreate)]
[MessageSummary("Create a project in the current space.")]
[ChangeRisk(ChangeRisk.Low)]
public class CreateProjectCommand : ICommand, ISpaceAssignable
{
    public CreateOrUpdateProjectModel Project { get; set; }
    int? ISpaceScoped.SpaceId => Project?.SpaceId;
    void ISpaceAssignable.AssignSpace(int spaceId) { if (Project != null) Project.SpaceId = spaceId; }
}

public class CreateProjectResponse : SquidResponse<ProjectDto>
{
}

