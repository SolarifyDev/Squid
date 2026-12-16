using Squid.Message.Attributes;
using Squid.Message.Enums.Assistant;

namespace Squid.Message.Models.Assistant;

public class AssistantConversationDto : IBaseModel
{
    public Guid Id { get; set; }

    public int SpaceId { get; set; }

    [NotLogged]
    public string Title { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    public DateTimeOffset UpdatedDate { get; set; }

    /// <summary>Who answers the conversation; fixed when it starts.</summary>
    public AssistantEngineDto Engine { get; set; } = new();
}

/// <summary>One message of a conversation as a person reads it. A tool call's arguments are what the model wrote; a tool result is what the tool answered the user.</summary>
public class AssistantMessageDto : IBaseModel
{
    public int Seq { get; set; }

    /// <summary><c>user</c>, <c>assistant</c> or <c>tool</c>.</summary>
    public string Role { get; set; }

    [NotLogged]
    public string Text { get; set; }

    [NotLogged]
    public List<AssistantToolCallDto> ToolCalls { get; set; } = new();

    public string ToolCallId { get; set; }

    public bool IsError { get; set; }

    public DateTimeOffset CreatedDate { get; set; }
}

public class AssistantToolCallDto : IBaseModel
{
    public string Id { get; set; }

    public string Name { get; set; }

    [NotLogged]
    public string ArgumentsJson { get; set; }
}

public class AssistantRunDto : IBaseModel
{
    public Guid Id { get; set; }

    public Guid ConversationId { get; set; }

    public AssistantRunStatus Status { get; set; }

    public AssistantRunErrorKind? ErrorKind { get; set; }

    /// <summary>A short, safe sentence; never a key or a provider's answer.</summary>
    public string ErrorMessage { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    public DateTimeOffset? StartedDate { get; set; }

    public DateTimeOffset? FinishedDate { get; set; }
}

/// <summary>A conversation with its messages in order, the run that is active in it now, if any, and its latest run whatever its status, so a client that reopens it can show how that run ended.</summary>
public class AssistantConversationDetailDto : AssistantConversationDto
{
    [NotLogged]
    public List<AssistantMessageDto> Messages { get; set; } = new();

    public AssistantRunDto ActiveRun { get; set; }

    /// <summary>The conversation's most recent run, active or ended (Completed, Cancelled, Failed); null when it never ran. Its <c>ErrorKind</c> says why a failed one failed.</summary>
    public AssistantRunDto LastRun { get; set; }
}

public class AssistantMessageSentDto : IBaseModel
{
    public AssistantMessageDto Message { get; set; }

    public AssistantRunDto Run { get; set; }
}

/// <summary>One event of a run as the stream sends it.</summary>
public class AssistantEventDto : IBaseModel
{
    public long Seq { get; set; }

    public string Kind { get; set; }

    public string PayloadJson { get; set; }

    public DateTimeOffset CreatedDate { get; set; }
}

/// <summary>Whether the in-product assistant can be used now, for a client deciding whether to show its button.</summary>
public class AssistantAvailabilityDto : IBaseModel
{
    /// <summary>The built-in engine can answer, as before computers could: a client that does not know <see cref="LocalEngines"/> offers nothing it cannot start. One that does shows the assistant when either is true.</summary>
    public bool Available { get; set; }

    /// <summary>The assistant is switched on and its model connection was tested.</summary>
    public bool Builtin { get; set; }

    /// <summary>An administrator allows people to run the assistant on their own computer.</summary>
    public bool LocalEngines { get; set; }
}

