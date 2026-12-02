namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>The resources a message acts on live in a space where the caller does not hold the message's permission.</summary>
public sealed class ResourceInUngrantedSpaceException(int resourceSpaceId, int? namedSpaceId) : ResourceNotFoundException
{
    public int ResourceSpaceId { get; } = resourceSpaceId;

    public int? NamedSpaceId { get; } = namedSpaceId;
}
