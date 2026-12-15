namespace Squid.Core.Services.Assistant.Conversations.Exceptions;

/// <summary>The message is empty or longer than allowed. Mapped to 400.</summary>
public sealed class AssistantMessageInvalidException(string reason) : InvalidOperationException($"The message is not valid: {reason}")
{
    public const string ErrorKind = "AssistantMessageInvalid";
}
