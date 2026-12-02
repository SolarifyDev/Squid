using Squid.Message.Models.Authorization;
using Squid.Message.Response;
using Squid.Message.Attributes;

namespace Squid.Message.Requests.Authorization;

[MessageSummary("Get the signed-in user's effective permissions.")]
public class GetMyPermissionsRequest : IRequest
{
}

public class GetMyPermissionsResponse : SquidResponse<UserPermissionSetDto>
{
}
