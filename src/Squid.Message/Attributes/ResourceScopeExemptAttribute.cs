namespace Squid.Message.Attributes;

/// <summary>
/// Declares that a property which looks like a resource id is deliberately not a resource the message acts on (a list filter, the scope
/// being assigned to a role, an identifier read some other way). The reason says why it is not checked.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ResourceScopeExemptAttribute(string reason) : Attribute
{
    public string Reason { get; } = reason;
}
