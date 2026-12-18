using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Spaces;
using Squid.Message.Response;

namespace Squid.Message.Commands.Spaces;

[RequiresPermission(Permission.SpaceEdit)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Update a space and its managers.")]
[ChangeRisk(ChangeRisk.High)]
public class UpdateSpaceCommand : ICommand
{
    [LocatesSpace]
    public int Id { get; set; }
    public string Name { get; set; }
    public string Slug { get; set; }
    public string Description { get; set; }
    public bool TaskQueueStopped { get; set; }
    public bool IsPrivate { get; set; }
    public RunbookRunRetentionPolicy DefaultRunbookRunRetentionPolicy { get; set; }
    public List<int> OwnerTeamIds { get; set; } = new();
    public List<int> OwnerUserIds { get; set; } = new();
}

public class UpdateSpaceResponse : SquidResponse<SpaceDto>
{
}
