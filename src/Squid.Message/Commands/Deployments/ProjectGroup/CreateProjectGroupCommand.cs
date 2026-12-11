using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ProjectGroup;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ProjectGroup;

[RequiresPermission(Permission.ProjectCreate)]
[SpaceLevelResource("creates a new project group, which no project group scope can name yet")]
[MessageSummary("Create a project group in the current space.")]
[ChangeRisk(ChangeRisk.Low)]
public class CreateProjectGroupCommand : ICommand, ISpaceAssignable
{
    public CreateOrUpdateProjectGroupModel ProjectGroup { get; set; }
    int? ISpaceScoped.SpaceId => ProjectGroup?.SpaceId;
    void ISpaceAssignable.AssignSpace(int spaceId) { if (ProjectGroup != null) ProjectGroup.SpaceId = spaceId; }
}

public class CreateProjectGroupResponse : SquidResponse<ProjectGroupDto>
{
}
