using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Spaces.Exceptions;

/// <summary>Thrown when a space does not exist. An <see cref="InvalidOperationException"/> with the message legacy routes always answered; canonical routes answer 404.</summary>
public sealed class SpaceNotFoundException(int spaceId) : InvalidOperationException($"Space {spaceId} not found"), IResourceNotFoundException
{
    public int SpaceId { get; } = spaceId;
}
