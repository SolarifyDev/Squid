using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.LifeCycle;

/// <summary>One page of the request space's lifecycles with their phases; as in the legacy list, a lifecycle without a phase is not listed.</summary>
[RequiresPermission(Permission.LifecycleView)]
[SpaceLevelResource("lifecycles are shared by projects across the space")]
[MessageSummary("List the lifecycles of the current space.")]
public class ListLifecyclesRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListLifecyclesResponse : SquidResponse<PagedResult<LifecycleDetailDto>>
{
}
