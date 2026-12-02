using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.TargetTag;

/// <summary>Deletes one target tag of the request's space; a tag of another space, or none, is not found.</summary>
[RequiresPermission(Permission.MachineEdit)]
[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
[MessageSummary("Delete a target tag from the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteTargetTagCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public int Id { get; set; }
}

public class DeleteTargetTagResponse : SquidResponse
{
}
