namespace Squid.Core.Services.Assistant.Settings.Exceptions;

public sealed class AssistantModelFormatNotFoundException(string kind) : InvalidOperationException($"The assistant has no model wire format \"{kind}\"")
{
    public string Kind { get; } = kind;
}
