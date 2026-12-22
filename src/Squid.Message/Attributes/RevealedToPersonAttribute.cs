namespace Squid.Message.Attributes;

/// <summary>
/// Marks a <see cref="SecretFieldAttribute"/> value of a response that a person needs but an AI agent must never see (a new API key's raw value).
/// When an AI agent made the call, the value is kept for the person who owns the agent's key, to view once on Squid's own page
/// (<c>/secrets/&lt;slotId&gt;</c>), and the link to that page is written into the named string property of the same object; the value itself
/// is masked in the agent's answer like any other secret. Anyone else gets the value as before and the link property stays empty.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class RevealedToPersonAttribute(string linkProperty) : Attribute
{
    public string LinkProperty { get; } = linkProperty;

    /// <summary>What the value is, in the person's words, shown on the page above it ("API key").</summary>
    public string Label { get; init; }
}
