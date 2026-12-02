using Squid.Message.Models.Authorization;
using Squid.Message.Response;
using Squid.Message.Attributes;

namespace Squid.Message.Requests.Authorization;

[MessageSummary("List every permission.")]
public class GetPermissionsRequest : IRequest
{
}

public class GetPermissionsResponse : SquidResponse<List<PermissionDto>>
{
}
