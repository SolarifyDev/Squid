using Squid.Message.Enums;

namespace Squid.Message.Attributes;

/// <summary>
/// Marks a property holding the id (an <c>int</c>, <c>int?</c> or a collection of them) of the resource a permissioned message acts on.
/// The authorization pipeline resolves the id to its projects, project groups and environments and refuses the message when the caller's
/// role scope does not cover them. Works on nested model properties too. Ids of zero or less count as "not supplied".
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ResourceScopeAttribute(ResourceKind kind) : Attribute
{
    public ResourceKind Kind { get; } = kind;
}
