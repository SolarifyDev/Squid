namespace Squid.Core.Services.AiAgents.Exceptions;

/// <summary>A command only a person signed in interactively may send (<c>[InteractiveSessionOnly]</c>) came with an API key or from an AI agent. Mapped to 403; nothing ran.</summary>
public sealed class InteractiveSessionRequiredException(string messageType) : InvalidOperationException("This operation requires a person signed in to Squid; API keys and AI agents cannot perform it")
{
    public const string ErrorKind = "InteractiveSessionRequired";

    public string MessageType { get; } = messageType;
}
