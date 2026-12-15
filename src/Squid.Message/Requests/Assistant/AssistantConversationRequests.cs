using Squid.Message.Attributes;
using Squid.Message.Models.Assistant;
using Squid.Message.Response;

namespace Squid.Message.Requests.Assistant;

/// <summary>The caller's own conversations in one space, most recently updated first. Someone else's, and those of other spaces, are never listed.</summary>
[MessageSummary("List your assistant conversations in a space.")]
public class ListAssistantConversationsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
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
