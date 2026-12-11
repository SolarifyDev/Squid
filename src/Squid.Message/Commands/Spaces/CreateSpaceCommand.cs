using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Spaces;
using Squid.Message.Response;

namespace Squid.Message.Commands.Spaces;

[RequiresPermission(Permission.SpaceCreate)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Create a space.")]
[ChangeRisk(ChangeRisk.High)]
public class CreateSpaceCommand : ICommand
{
    public string Name { get; set; }
    public string Slug { get; set; }
    public string Description { get; set; }
    public bool IsPrivate { get; set; }
    public List<int> OwnerTeamIds { get; set; } = new();
    public List<int> OwnerUserIds { get; set; } = new();
}

public class CreateSpaceResponse : SquidResponse<SpaceDto>
{
}
