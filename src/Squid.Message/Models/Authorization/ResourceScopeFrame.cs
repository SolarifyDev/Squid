using Squid.Message.Enums;

namespace Squid.Message.Models.Authorization;

/// <summary>
/// Whose scope narrows the lists read while one message is handled: the caller and the permissions the message requires, in its space.
/// A frame without a user (internal callers, messages without a permission) narrows nothing.
/// </summary>
public sealed record ResourceScopeFrame(int? UserId, IReadOnlyList<Permission> Permissions, int? SpaceId)
{
    public static ResourceScopeFrame Unrestricted { get; } = new(null, [], null);
}
