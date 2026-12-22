namespace Squid.Message.Models.Assistant;

/// <summary>The kinds of engine a conversation can have. Stored in <c>assistant_conversation.engine</c> and sent on the wire: never change one.</summary>
public static class AssistantEngineKinds
{
    /// <summary>The server calls the model it is configured with.</summary>
    public const string Builtin = "builtin";

    /// <summary>A harness on the person's own paired computer answers.</summary>
    public const string Local = "local";
}

/// <summary>The engine a new conversation asks for.</summary>
public class AssistantEngineRequestDto : IBaseModel
{
    public string Kind { get; set; }

    public Guid? RunnerId { get; set; }

    public string Harness { get; set; }
}

/// <summary>The engine of a conversation: only <see cref="Kind"/> is set for the built-in one.</summary>
public class AssistantEngineDto : IBaseModel
{
    public string Kind { get; set; } = AssistantEngineKinds.Builtin;

    public Guid? RunnerId { get; set; }

    public string RunnerName { get; set; }

    public string Harness { get; set; }

    public string HarnessName { get; set; }

    /// <summary>Whether the computer was seen recently; null for the built-in engine.</summary>
    public bool? Online { get; set; }
}
