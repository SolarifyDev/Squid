using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Commands.ProjectTriggers;

[RequiresPermission(Permission.ProjectEdit)]
[MessageSummary("Update the configuration of a project deployment trigger.")]
[ChangeRisk(ChangeRisk.High)]
[SeeAlso(ProjectTriggerHints.DescribeTriggerConfiguration)]
public sealed class UpdateProjectTriggerCommand : ProjectTriggerWriteCommand
{
    [FromRouteValue("id")]
    public int TriggerId { get; set; }

    public int ExpectedRevision { get; set; }
}

public sealed class UpdateProjectTriggerResponse : SquidResponse<ProjectTriggerChangeDto>
{
}
