using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>Thrown when a role assignment's scope names resources of another space: a scope only narrows the role within the assignment's own space. Answers 400.</summary>
public sealed class RoleScopeInAnotherSpaceException(ResourceKind kind, IReadOnlyList<int> ids, int spaceId) : InvalidOperationException($"{kind} ids {string.Join(", ", ids)} are not in space {spaceId}, the space of the role assignment")
{
    public ResourceKind Kind { get; } = kind;

    public IReadOnlyList<int> Ids { get; } = ids;

    public int SpaceId { get; } = spaceId;
}
