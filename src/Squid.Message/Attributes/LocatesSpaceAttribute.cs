using Squid.Message.Enums;

namespace Squid.Message.Attributes;

/// <summary>
/// Marks a property of a message that is not <c>ISpaceScoped</c> but still says which space it acts in: a space id itself (the space a space
/// command acts on, the space a team is created in), or the id of a resource of <see cref="Kind"/> whose space it is (a team). Only the AI-agent
/// gate reads it, to apply the agent policy of that space; authorization does not, so declaring it changes nothing for anyone else. A value of
/// 0 names no space.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class LocatesSpaceAttribute : Attribute
{
    /// <summary>The property is a space id.</summary>
    public LocatesSpaceAttribute()
    {
    }

    /// <summary>The property is the id of a resource of <paramref name="kind"/>; its space is the message's.</summary>
    public LocatesSpaceAttribute(ResourceKind kind)
    {
        Kind = kind;
    }

    public ResourceKind? Kind { get; }
}
