using Squid.Message.Attributes;
using Squid.Message.Models.Assistant.Runners;
using Squid.Message.Response;

namespace Squid.Message.Requests.Assistant;

/// <summary>The signed-in person's own paired computers, newest first. Someone else's are never listed.</summary>
[MessageSummary("List your paired computers.")]
[HumanOnly]
public class ListAssistantRunnersRequest : PagedRequest, IRequest
{
}

public class ListAssistantRunnersResponse : SquidResponse<PagedResult<AssistantRunnerDto>>
{
}
