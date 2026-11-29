namespace Squid.Message.Models.Authorization;

/// <summary>
/// The caller's grants for the permissions of the message being handled, as authorization loaded them; lists read while the message runs
/// are narrowed by them and mid-flow targets are checked against them. A frame without grants (internal callers, messages without a
/// permission) narrows nothing.
/// </summary>
public sealed record ResourceScopeFrame(IReadOnlyList<PermissionGrants> Grants)
{
    public static ResourceScopeFrame Unrestricted { get; } = new([]);
}
