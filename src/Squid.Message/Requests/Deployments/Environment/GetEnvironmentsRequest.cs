using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;
using Squid.Message.Models.Deployments.Environment;

namespace Squid.Message.Requests.Deployments.Environment;

[RequiresPermission(Permission.EnvironmentView)]
[SpaceLevelResource("list; results are narrowed to the caller's scope by the list query")]
[MessageSummary("List the environments of the current space.")]
public class GetEnvironmentsRequest : IPaginatedRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    public int PageIndex { get; set; } = 1;

    public int PageSize { get; set; } = 20;
}

public class GetEnvironmentsResponse : SquidResponse<GetEnvironmentsResponseData>
{
}

public class GetEnvironmentsResponseData
{
    public int Count { get; set; }

    public List<EnvironmentDto> Environments { get; set; }
}
