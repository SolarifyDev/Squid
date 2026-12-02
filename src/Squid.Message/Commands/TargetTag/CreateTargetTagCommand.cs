using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.TargetTag;
using Squid.Message.Response;

namespace Squid.Message.Commands.TargetTag;

[RequiresPermission(Permission.MachineEdit)]
[SpaceLevelResource("machine policies and target tags are shared by machines across the space")]
[MessageSummary("Create a target tag in the current space.")]
[ChangeRisk(ChangeRisk.Low)]
public class CreateTargetTagCommand : ICommand, ISpaceScoped
{
    public string Name { get; set; }

    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
}

public class CreateTargetTagResponse : SquidResponse<CreateTargetTagResponseData>
{
}

public class CreateTargetTagResponseData
{
    public TargetTagDto TargetTag { get; set; }
}
