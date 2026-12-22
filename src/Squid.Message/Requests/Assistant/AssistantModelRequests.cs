using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Assistant;
using Squid.Message.Response;

namespace Squid.Message.Requests.Assistant;

[RequiresPermission(Permission.AdministerSystem)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Get the assistant's model connection settings.")]
public class GetAssistantModelSettingsRequest : IRequest
{
}

public class GetAssistantModelSettingsResponse : SquidResponse<AssistantModelSettingsDto>
{
}

[RequiresPermission(Permission.AdministerSystem)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("List the wire formats the assistant can speak to a model.")]
public class ListAssistantModelFormatsRequest : PagedRequest, IRequest
{
}

public class ListAssistantModelFormatsResponse : SquidResponse<PagedResult<AssistantModelFormatDescriptor>>
{
}
