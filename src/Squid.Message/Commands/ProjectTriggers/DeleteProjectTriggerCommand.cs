using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Commands.ProjectTriggers;

[RequiresPermission(Permission.ProjectEdit)]
[MessageSummary("Delete a project deployment trigger.")]
[ChangeRisk(ChangeRisk.High)]
public sealed class DeleteProjectTriggerCommand : ProjectTriggerRevisionCommand
{
}

public sealed class DeleteProjectTriggerResponse : SquidResponse<ProjectTriggerChangeDto>
{
}
