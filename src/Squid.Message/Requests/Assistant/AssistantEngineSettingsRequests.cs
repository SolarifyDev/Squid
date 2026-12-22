using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Assistant;
using Squid.Message.Response;

namespace Squid.Message.Requests.Assistant;

[RequiresPermission(Permission.AdministerSystem)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Get whether people may run the assistant on their own computer.")]
public class GetAssistantEngineSettingsRequest : IRequest
{
}

public class GetAssistantEngineSettingsResponse : SquidResponse<AssistantEngineSettingsDto>
{
}
