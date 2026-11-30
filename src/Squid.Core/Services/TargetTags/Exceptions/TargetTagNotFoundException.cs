namespace Squid.Core.Services.TargetTags.Exceptions;

/// <summary>Thrown when a target tag does not exist in the request's space (a tag of another space counts as absent). Mapped to HTTP 404 by the <c>GlobalExceptionFilter</c>.</summary>
public sealed class TargetTagNotFoundException(int targetTagId, int spaceId) : InvalidOperationException($"Target tag {targetTagId} not found in space {spaceId}")
{
    public int TargetTagId { get; } = targetTagId;

    public int SpaceId { get; } = spaceId;
}
