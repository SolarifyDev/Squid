using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Commands.ProjectTriggers;

[RequiresPermission(Permission.ProjectEdit)]
[MessageSummary("Enable a project deployment trigger.")]
[ChangeRisk(ChangeRisk.High)]
public sealed class EnableProjectTriggerCommand : ProjectTriggerRevisionCommand
{
}

public sealed class EnableProjectTriggerResponse : SquidResponse<ProjectTriggerChangeDto>
{
}
