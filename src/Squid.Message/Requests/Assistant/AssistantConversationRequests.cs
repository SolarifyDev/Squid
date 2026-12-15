using Squid.Message.Attributes;
using Squid.Message.Models.Assistant;
using Squid.Message.Response;

namespace Squid.Message.Requests.Assistant;

/// <summary>The caller's own conversations, most recently updated first. Someone else's are never listed.</summary>
[MessageSummary("List your assistant conversations.")]
public class ListAssistantConversationsRequest : PagedRequest, IRequest
{
}

public class ListAssistantConversationsResponse : SquidResponse<PagedResult<AssistantConversationDto>>
{
}

[MessageSummary("Get one of your assistant conversations with its messages.")]
public class GetAssistantConversationRequest : IRequest
{
    public Guid ConversationId { get; set; }
}

public class GetAssistantConversationResponse : SquidResponse<AssistantConversationDetailDto>
{
}

[MessageSummary("Get the state of an assistant run.")]
public class GetAssistantRunRequest : IRequest
{
    public Guid ConversationId { get; set; }

    public Guid RunId { get; set; }
}

public class GetAssistantRunResponse : SquidResponse<AssistantRunDto>
{
}
