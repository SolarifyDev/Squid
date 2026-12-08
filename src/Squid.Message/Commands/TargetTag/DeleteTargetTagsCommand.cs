using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.TargetTag;

[RequiresPermission(Permission.MachineEdit)]
[MessageSummary("Delete target tags from the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteTargetTagsCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.TargetTag)]
    public List<int> Ids { get; set; }
}

public class DeleteTargetTagsResponse : SquidResponse<DeleteTargetTagsResponseData>
{
}

public class DeleteTargetTagsResponseData
{
    public List<int> FailIds { get; set; }
}
