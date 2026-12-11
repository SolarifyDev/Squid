using Squid.Message.Enums;

namespace Squid.Core.Services.Spaces.Exceptions;

/// <summary>
/// Thrown when a resource of a space is written to reference resources that do not exist in that space. The message names the kind and the
/// ids only: an id of another space reads exactly like one that does not exist, so it reveals nothing about other spaces. Answers 400.
/// </summary>
public sealed class ReferencesOutsideSpaceException(int spaceId, ResourceKind kind, IReadOnlyList<int> ids) : InvalidOperationException($"{kind} {string.Join(", ", ids)} not found in space {spaceId}")
{
    public int SpaceId { get; } = spaceId;

    public ResourceKind Kind { get; } = kind;

    public IReadOnlyList<int> Ids { get; } = ids;
}
