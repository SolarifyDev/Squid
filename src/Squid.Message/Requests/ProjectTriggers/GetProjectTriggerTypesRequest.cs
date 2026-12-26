using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Message.Requests.ProjectTriggers;

[RequiresPermission(Permission.ProjectView)]
[MessageSummary("List the deployment trigger types and actions available for a project.")]
[SeeAlso(Commands.ProjectTriggers.ProjectTriggerHints.DescribeTriggerConfiguration)]
public sealed class GetProjectTriggerTypesRequest : ProjectTriggerPageRequest
{
}

public sealed class GetProjectTriggerTypesResponse : SquidResponse<PagedResult<ProjectTriggerCapability>>
{
}
