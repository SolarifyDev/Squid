using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Message.Requests.Deployments.Variable;

[RequiresPermission(Permission.VariableView)]
[MessageSummary("Get a variable set.")]
public class GetVariableSetRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.VariableSet)]
    public int Id { get; set; }
}

public class GetVariableSetResponse : SquidResponse<GetVariableSetResponseData>
{
}

public class GetVariableSetResponseData
{
    public VariableSetDto VariableSet { get; set; }
}
