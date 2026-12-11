namespace Squid.Message.Attributes;

/// <summary>
/// Marks the property that names a message's resource type (an account's <c>AccountType</c>, a feed's <c>FeedType</c>) in the resource type
/// catalog of <see cref="Kind"/> (<c>ResourceTypeKinds</c>). The catalog then says which fields that type takes, which are required and which are
/// secret. <see cref="Edit"/> marks an edit: a field it leaves out keeps its stored value, so none is required.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ResourceTypeDiscriminatorAttribute(string kind) : Attribute
{
    public string Kind { get; } = kind;

    public bool Edit { get; init; }
}
