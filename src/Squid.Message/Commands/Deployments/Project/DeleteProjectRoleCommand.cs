using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Project;

/// <summary>Takes a role on a project away; a role that is not held on this project alone is not found.</summary>
[RequiresPermission(Permission.ProjectAccessEdit)]
[MessageSummary("Take away the role somebody holds on a project.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class DeleteProjectRoleCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    [ResourceScopeExempt("only a role on the named project is found")]
    public int ProjectRoleId { get; set; }
}

public class DeleteProjectRoleResponse : SquidResponse
{
}
