using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.PackageStorage;
using Squid.Message.Response;

namespace Squid.Message.Requests.PackageStorage;

/// <summary>One page of the kinds of package store this server can use and the settings each takes, ordered by display name.</summary>
[RequiresPermission(Permission.AdministerSystem)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("List the kinds of package store this server supports.")]
public class PackageStoreProviderListRequest : PagedRequest, IRequest
{
}

public class PackageStoreProviderListResponse : SquidResponse<PagedResult<PackageStoreProviderDescriptor>>
{
}
