namespace Squid.Api.Assistant.Exceptions;

/// <summary>The tool exists but the assistant may not run it (it is not read-only): nothing ran.</summary>
public sealed class AssistantToolNotAllowedException(string tool) : InvalidOperationException($"The assistant may only run read-only tools, and {tool} is not one")
{
    public string Tool { get; } = tool;
}
