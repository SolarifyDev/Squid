using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Variable;

/// <summary>
/// One variable set of the request space with its variables, every sensitive value masked as on the legacy read; a set of another space, or
/// none, is not found.
/// </summary>
[RequiresPermission(Permission.VariableView)]
[MessageSummary("Get a variable set of the current space with its variables.")]
public class GetVariableSetDetailRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.VariableSet)]
    public int Id { get; set; }
}

public class GetVariableSetDetailResponse : SquidResponse<GetVariableSetResponseData>
{
}
