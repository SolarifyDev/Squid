namespace Squid.Core.Services.Assistant.Conversations.Exceptions;

/// <summary>A conversation was started without saying which space it works in. Mapped to 400.</summary>
public sealed class AssistantSpaceRequiredException() : InvalidOperationException("A conversation needs a space: send spaceId, or the X-Space-Id header")
{
    public const string ErrorKind = "AssistantSpaceRequired";
}
