namespace Squid.Api.Assistant.Exceptions;

/// <summary>The arguments the model gave are not a JSON object: nothing ran.</summary>
public sealed class AssistantToolArgumentsInvalidException(string tool, string reason) : InvalidOperationException($"The arguments of {tool} are not a JSON object: {reason}")
{
    public string Tool { get; } = tool;
}
