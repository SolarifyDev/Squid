using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Requests.ProjectTriggers;

[RequiresPermission(Permission.ProjectView)]
[MessageSummary("List the runs of a project deployment trigger.")]
public sealed class GetProjectTriggerHistoryRequest : ProjectTriggerPageRequest
{
    [FromRouteValue("id")]
    public int TriggerId { get; set; }
}

public sealed class GetProjectTriggerHistoryResponse : SquidResponse<PagedResult<ProjectTriggerRunDto>>
{
}
