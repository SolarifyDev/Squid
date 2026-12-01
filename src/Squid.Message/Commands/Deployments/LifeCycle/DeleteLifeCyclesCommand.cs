using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.LifeCycle;

[RequiresPermission(Permission.LifecycleDelete)]
[SpaceLevelResource("lifecycles are shared by projects across the space")]
public class DeleteLifeCyclesCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [FromRouteValue("id")]
    public List<int> Ids { get; set; }
}

public class DeleteLifeCyclesResponse : SquidResponse<DeleteLifeCyclesResponseData>
{
}

public class DeleteLifeCyclesResponseData : IReportsFailedIds
{
    public List<int> FailIds { get; set; }
}
