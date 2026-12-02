namespace Squid.Message.Attributes;

/// <summary>
/// Marks a property whose value can never start or end with whitespace: an ID, key or ARN drawn from a fixed alphabet
/// (an AWS access key ID or secret access key, a role ARN, an Azure tenant ID). Whitespace pasted around such a value
/// (a space, tab, line break, non-breaking space) would make it silently invalid, so it is removed when the value is
/// saved and when it is used. Never put it on a password, certificate, private key or token, whose exact bytes matter.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class TrimmedFieldAttribute : Attribute
{
}
