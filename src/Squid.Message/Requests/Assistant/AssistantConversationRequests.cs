using Squid.Message.Attributes;
using Squid.Message.Models.Assistant;
using Squid.Message.Response;

namespace Squid.Message.Requests.Assistant;

/// <summary>The caller's own conversations in one space, most recently updated first. Someone else's, and those of other spaces, are never listed. A person's own transcripts: an AI agent, the assistant itself included, is refused.</summary>
[MessageSummary("List your assistant conversations in a space.")]
[HumanOnly]
public class ListAssistantConversationsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListAssistantConversationsResponse : SquidResponse<PagedResult<AssistantConversationDto>>
{
}

[MessageSummary("Get one of your assistant conversations with its messages.")]
[HumanOnly]
public class GetAssistantConversationRequest : IRequest
{
    public Guid ConversationId { get; set; }
}

public class GetAssistantConversationResponse : SquidResponse<AssistantConversationDetailDto>
{
}

[MessageSummary("Get the state of an assistant run.")]
[HumanOnly]
public class GetAssistantRunRequest : IRequest
{
    public Guid ConversationId { get; set; }

    public Guid RunId { get; set; }
}

public class GetAssistantRunResponse : SquidResponse<AssistantRunDto>
{
}

/// <summary>Whether the assistant is switched on and its connection was tested. Any signed-in caller, in no particular space; it names no setting beyond that one answer.</summary>
[MessageSummary("Get whether the in-product assistant can be used.")]
public class GetAssistantAvailabilityRequest : IRequest
{
}

public class GetAssistantAvailabilityResponse : SquidResponse<AssistantAvailabilityDto>
{
}
