using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.LifeCycle;

[RequiresPermission(Permission.LifecycleDelete)]
[MessageSummary("Delete lifecycles from the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteLifeCyclesCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [FromRouteValue("id")]
    [ResourceScope(ResourceKind.Lifecycle)]
    public List<int> Ids { get; set; }
}

public class DeleteLifeCyclesResponse : SquidResponse<DeleteLifeCyclesResponseData>
{
}

public class DeleteLifeCyclesResponseData : IReportsFailedIds
{
    public List<int> FailIds { get; set; }
}
