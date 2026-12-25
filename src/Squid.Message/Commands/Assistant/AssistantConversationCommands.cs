using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Assistant;
using Squid.Message.Response;

namespace Squid.Message.Commands.Assistant;

/// <summary>Starts a conversation of the signed-in person in a space. The space must be one the person is a member of and one where AI agents are not disabled.</summary>
[MessageSummary("Start an assistant conversation in a space.")]
[ChangeRisk(ChangeRisk.Low)]
[HumanOnly]
[InteractiveSessionOnly]
public class CreateAssistantConversationCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    /// <summary>Optional; the first message names the conversation when it is left out.</summary>
    [NotLogged]
    public string Title { get; set; }

    /// <summary>Who answers. Left out, or <c>{ "kind": "builtin" }</c>, is the assistant of the server's own model connection; <c>{ "kind": "local", "runnerId", "harness" }</c> is a harness on the person's own paired computer. Never changes afterwards.</summary>
    public AssistantEngineRequestDto Engine { get; set; }
}

public class CreateAssistantConversationResponse : SquidResponse<AssistantConversationDto>
{
}

/// <summary>Adds a message to one of the caller's conversations and queues the run that answers it. Refused with 409 while a run is active in the conversation.</summary>
[MessageSummary("Send a message to the assistant and start its run.")]
[ChangeRisk(ChangeRisk.Low)]
[HumanOnly]
[InteractiveSessionOnly]
public class SendAssistantMessageCommand : ICommand
{
    public Guid ConversationId { get; set; }

    [NotLogged]
    public string Text { get; set; }
}

public class SendAssistantMessageResponse : SquidResponse<AssistantMessageSentDto>
{
}

/// <summary>Asks an active run to stop. A queued run stops at once; a running one stops within a moment and ends as Cancelled.</summary>
[MessageSummary("Cancel an assistant run.")]
[ChangeRisk(ChangeRisk.Low)]
[HumanOnly]
[InteractiveSessionOnly]
public class CancelAssistantRunCommand : ICommand
{
    public Guid ConversationId { get; set; }

    public Guid RunId { get; set; }
}

public class CancelAssistantRunResponse : SquidResponse<AssistantRunDto>
{
}

/// <summary>Deletes one of the caller's conversations with its messages, runs and events, and any approval its runs left pending. Refused with 409 while a run is active in it; a conversation that is not the caller's is not found.</summary>
[MessageSummary("Delete an assistant conversation.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class DeleteAssistantConversationCommand : ICommand
{
    public Guid ConversationId { get; set; }
}

public class DeleteAssistantConversationResponse : SquidResponse
{
}
