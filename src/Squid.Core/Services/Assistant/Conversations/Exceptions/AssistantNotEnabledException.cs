namespace Squid.Core.Services.Assistant.Conversations.Exceptions;

/// <summary>The assistant is switched off (or has no model connection yet). Mapped to 409.</summary>
public sealed class AssistantNotEnabledException() : InvalidOperationException("The assistant is not enabled on this Squid instance")
{
    public const string ErrorKind = "AssistantNotEnabled";
}
