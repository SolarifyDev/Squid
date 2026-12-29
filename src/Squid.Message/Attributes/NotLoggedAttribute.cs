namespace Squid.Message.Attributes;

/// <summary>
/// Marks a property whose value is a person's own content (a chat message, a conversation's title, what a tool was asked and answered). The value is still sent and returned as it is; only the
/// server's log never carries it: a line shows its length instead (a text) or its count (a list). Unlike <see cref="SecretFieldAttribute"/> it is no secret, so it is neither masked for an AI agent nor
/// kept out of an audit record.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class NotLoggedAttribute : Attribute
{
    /// <summary>The line also shows the SHA-256 of a text, so that two of them can be told apart.</summary>
    public bool WithSha256 { get; set; }
}
