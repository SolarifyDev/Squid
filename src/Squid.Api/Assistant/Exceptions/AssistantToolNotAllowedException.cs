namespace Squid.Api.Assistant.Exceptions;

/// <summary>The tool exists but the assistant may not run it (it is neither read-only nor the apply of a plan): nothing ran.</summary>
public sealed class AssistantToolNotAllowedException(string tool) : InvalidOperationException($"The assistant may only run read-only tools and apply plans, and {tool} is neither")
{
    public string Tool { get; } = tool;
}
