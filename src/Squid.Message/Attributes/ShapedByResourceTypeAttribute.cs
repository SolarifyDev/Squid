namespace Squid.Message.Attributes;

/// <summary>
/// Marks an object whose members are the fields the resource type catalog declares for the type the message's
/// <see cref="ResourceTypeDiscriminatorAttribute"/> property names (an account's credentials, a feed's properties). Inside it, only a field the
/// catalog marks secret is a secret for a plan; while the type is unknown every member of a <see cref="SecretFieldAttribute"/> object is.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ShapedByResourceTypeAttribute : Attribute
{
}
