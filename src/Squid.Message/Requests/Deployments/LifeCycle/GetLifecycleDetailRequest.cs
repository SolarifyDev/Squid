using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.LifeCycle;

/// <summary>One lifecycle of the request space with its phases; a lifecycle of another space, or none, is not found.</summary>
[RequiresPermission(Permission.LifecycleView)]
public class GetLifecycleDetailRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Lifecycle)]
    public int Id { get; set; }
}

public class GetLifecycleDetailResponse : SquidResponse<LifecycleDetailDto>
{
}
