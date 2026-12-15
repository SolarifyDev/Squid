namespace Squid.Api.Assistant.Exceptions;

/// <summary>The model named a tool the server does not have: nothing ran.</summary>
public sealed class AssistantToolUnknownException(string tool) : InvalidOperationException($"There is no tool named {tool}")
{
    public string Tool { get; } = tool;
}
