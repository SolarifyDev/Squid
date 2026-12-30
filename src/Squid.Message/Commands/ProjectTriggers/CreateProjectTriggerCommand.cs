using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Commands.ProjectTriggers;

[RequiresPermission(Permission.ProjectEdit)]
[MessageSummary("Create a deployment trigger for a project.")]
[ChangeRisk(ChangeRisk.High)]
[SeeAlso(ProjectTriggerHints.DescribeTriggerConfiguration)]
public sealed class CreateProjectTriggerCommand : ProjectTriggerWriteCommand
{
    public bool IsDisabled { get; set; }
}

public sealed class CreateProjectTriggerResponse : SquidResponse<ProjectTriggerChangeDto>
{
}
