using Squid.Message.Attributes;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Requests.ProjectTriggers;

[MessageSummary("List the deployment trigger types and actions available for a project.")]
public sealed class GetProjectTriggerTypesRequest : ProjectTriggerProjectScope, IRequest
{
}

public sealed class GetProjectTriggerTypesResponse : SquidResponse<PagedResult<ProjectTriggerCapability>>
{
}
