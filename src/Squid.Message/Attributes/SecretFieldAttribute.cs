namespace Squid.Message.Attributes;

/// <summary>
/// Marks a property whose value is a secret (a password, key, token, private key). A secret is never echoed back to a
/// client or written into an audit record, and an edit that leaves it out keeps the stored value instead of clearing it.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SecretFieldAttribute : Attribute
{
    /// <summary>
    /// The sibling properties naming the address this secret is used against (a proxy's host and port, a gateway's URL). An edit that changes any of
    /// them while keeping the stored secret (masked or left out) is refused, so a stored secret only ever goes to the address it was entered for.
    /// URL values compare by origin (scheme, host, port); other values compare trimmed and case-insensitively.
    /// </summary>
    public string[] BoundTo { get; set; } = [];
}
