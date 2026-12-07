using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Requests.ProjectTriggers;

[RequiresPermission(Permission.ProjectView)]
[MessageSummary("Get a project deployment trigger.")]
public sealed class GetProjectTriggerRequest : ProjectTriggerProjectScope, IRequest
{
    [FromRouteValue("id")]
    public int TriggerId { get; set; }
}

public sealed class GetProjectTriggerResponse : SquidResponse<ProjectTriggerDto>
{
}
