using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.LifeCycle;

/// <summary>One lifecycle of the request space with its phases; a lifecycle of another space, or none, is not found.</summary>
[RequiresPermission(Permission.LifecycleView)]
[SpaceLevelResource("lifecycles are shared by projects across the space")]
public class GetLifecycleDetailRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public int Id { get; set; }
}

public class GetLifecycleDetailResponse : SquidResponse<LifecycleDetailDto>
{
}
