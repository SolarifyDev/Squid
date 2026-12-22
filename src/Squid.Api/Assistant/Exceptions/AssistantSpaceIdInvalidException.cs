namespace Squid.Api.Assistant.Exceptions;

/// <summary>The call names no real space (id zero or below): a call always works in one space, never in none or all of them.</summary>
public sealed class AssistantSpaceIdInvalidException(int spaceId) : InvalidOperationException($"Assistant calls work in one space, and {spaceId} is not a space id")
{
    public int SpaceId { get; } = spaceId;
}
