using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ProjectGroup;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ProjectGroup;

[RequiresPermission(Permission.ProjectEdit)]
[MessageSummary("Update a project group.")]
[ChangeRisk(ChangeRisk.Low)]
public class UpdateProjectGroupCommand : ICommand, ISpaceAssignable
{
    [ResourceScope(ResourceKind.ProjectGroup)]
    public int Id { get; set; }

    public CreateOrUpdateProjectGroupModel ProjectGroup { get; set; }
    int? ISpaceScoped.SpaceId => ProjectGroup?.SpaceId;
    void ISpaceAssignable.AssignSpace(int spaceId) { if (ProjectGroup != null) ProjectGroup.SpaceId = spaceId; }
}

public class UpdateProjectGroupResponse : SquidResponse<ProjectGroupDto>
{
}
