namespace Squid.Message.Attributes;

/// <summary>
/// Marks a property whose value is a secret (a password, key, token, private key). A secret is never echoed back to a
/// client or written into an audit record, and an edit that leaves it out keeps the stored value instead of clearing it.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SecretFieldAttribute : Attribute
{
}
