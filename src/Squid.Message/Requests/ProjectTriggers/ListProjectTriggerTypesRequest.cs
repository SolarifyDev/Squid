using Squid.Message.Attributes;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Requests.ProjectTriggers;

[MessageSummary("List the project deployment trigger types and actions Squid supports.")]
public sealed class ListProjectTriggerTypesRequest : PagedRequest, IRequest
{
    public string TriggerType { get; set; }
}

public sealed class ListProjectTriggerTypesResponse : SquidResponse<PagedResult<ProjectTriggerTypeSummaryDto>>
{
}
