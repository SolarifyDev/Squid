using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Commands.ProjectTriggers;

[RequiresPermission(Permission.ProjectEdit)]
[MessageSummary("Disable a project deployment trigger.")]
[ChangeRisk(ChangeRisk.High)]
public sealed class DisableProjectTriggerCommand : ProjectTriggerRevisionCommand
{
}

public sealed class DisableProjectTriggerResponse : SquidResponse<ProjectTriggerChangeDto>
{
}
