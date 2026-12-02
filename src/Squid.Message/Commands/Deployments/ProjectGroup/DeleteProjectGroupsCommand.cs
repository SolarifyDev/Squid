using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ProjectGroup;

[RequiresPermission(Permission.ProjectDelete)]
[MessageSummary("Delete project groups from the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteProjectGroupsCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.ProjectGroup)]
    [FromRouteValue("id")]
    public List<int> Ids { get; set; }
}

public class DeleteProjectGroupsResponse : SquidResponse<DeleteProjectGroupsResponseData>
{
}

public class DeleteProjectGroupsResponseData : IReportsFailedIds
{
    public List<int> FailIds { get; set; }
}
