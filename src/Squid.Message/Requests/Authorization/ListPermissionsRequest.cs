using Squid.Message.Models.Authorization;
using Squid.Message.Response;
using Squid.Message.Attributes;

namespace Squid.Message.Requests.Authorization;

/// <summary>One page of the permission catalog, in catalog order. Readable by every signed-in caller, like the catalog it pages.</summary>
[MessageSummary("List the permission catalog.")]
public class ListPermissionsRequest : PagedRequest, IRequest
{
}

public class ListPermissionsResponse : SquidResponse<PagedResult<PermissionDto>>
{
}
