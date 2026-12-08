using Squid.Message.Enums;

namespace Squid.Message.Attributes;

/// <summary>
/// Marks a property (of a message or of a model it carries) holding ids of resources of <see cref="Kind"/> the message makes it act on without
/// naming them as <c>[ResourceScope]</c> (a lifecycle phase's environments). Only the AI-agent risk check reads it, to tell whether the change
/// reaches a protected environment; authorization does not, so declaring it changes nothing for anyone else.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ReferencesResourceAttribute(ResourceKind kind) : Attribute
{
    public ResourceKind Kind { get; } = kind;
}
