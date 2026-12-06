using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.PackageStorage;
using Squid.Message.Response;

namespace Squid.Message.Requests.PackageStorage;

/// <summary>One page of the package stores, ordered by name. Secret values are never returned, only whether each is stored.</summary>
[RequiresPermission(Permission.AdministerSystem)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("List the package stores.")]
public class PackageStoreListRequest : PagedRequest, IRequest
{
}

public class PackageStoreListResponse : SquidResponse<PagedResult<PackageStoreDto>>
{
}
