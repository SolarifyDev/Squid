using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Requests.ProjectTriggers;

[RequiresPermission(Permission.ProjectView)]
[MessageSummary("List the deployment triggers of a project.")]
public sealed class GetProjectTriggersRequest : ProjectTriggerPageRequest
{
}

public sealed class GetProjectTriggersResponse : SquidResponse<PagedResult<ProjectTriggerSummaryDto>>
{
}
