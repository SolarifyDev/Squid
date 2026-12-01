using Squid.Message.Models.Authorization;
using Squid.Message.Response;

namespace Squid.Message.Requests.Authorization;

/// <summary>One page of the permission catalog, in catalog order. Readable by every signed-in caller, like the catalog it pages.</summary>
public class ListPermissionsRequest : PagedRequest, IRequest
{
}

public class ListPermissionsResponse : SquidResponse<PagedResult<PermissionDto>>
{
}
