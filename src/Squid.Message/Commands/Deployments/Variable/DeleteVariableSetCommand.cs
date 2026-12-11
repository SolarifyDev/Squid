using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Variable;

[RequiresPermission(Permission.VariableEdit)]
[MessageSummary("Delete a variable set.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteVariableSetCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.VariableSet)]
    public int Id { get; set; }
}

public class DeleteVariableSetResponse : SquidResponse<DeleteVariableSetResponseData>
{
}

public class DeleteVariableSetResponseData
{
    public string Message { get; set; }
}
