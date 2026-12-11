using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Environment;

[RequiresPermission(Permission.EnvironmentDelete)]
[MessageSummary("Delete environments from the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteEnvironmentsCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Environment)]
    [FromRouteValue("id")]
    public List<int> Ids { get; set; }
}

public class DeleteEnvironmentsResponse : SquidResponse<DeleteEnvironmentsResponseData>
{
}

public class DeleteEnvironmentsResponseData : IReportsFailedIds
{
    public List<int> FailIds { get; set; }
}
