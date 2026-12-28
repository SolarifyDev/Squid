using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Project;

/// <summary>Sets who a project is open to. It counts in every environment, so a role limited to some environments does not suffice.</summary>
[RequiresPermission(Permission.ProjectAccessEdit)]
[MessageSummary("Set who a project is open to.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class UpdateProjectAccessCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    /// <summary>Required: leaving it out must not let more people in.</summary>
    public ProjectAccess? Access { get; set; }
}

public class UpdateProjectAccessResponse : SquidResponse<ProjectAccessDto>
{
}
