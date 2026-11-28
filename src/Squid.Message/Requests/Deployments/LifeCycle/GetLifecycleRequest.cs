using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.LifeCycle;

[RequiresPermission(Permission.LifecycleView)]
public class GetLifecycleRequest : IPaginatedRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    public int PageIndex { get; set; } = 1;
    
    public int PageSize { get; set; } = 20;
    
    public string Keyword { get; set; }
}

public class GetLifeCycleResponse : SquidResponse<GetLifeCycleResponseData>
{
}

public class GetLifeCycleResponseData
{
    public int Count { get; set; }
    
    public List<LifecycleDetailDto> LifeCycles { get; set; }
}