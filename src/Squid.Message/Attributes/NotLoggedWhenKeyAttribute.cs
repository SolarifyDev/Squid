namespace Squid.Message.Attributes;

/// <summary>As <see cref="NotLoggedAttribute"/>, for the value of a step's property, and only of the properties named here: the log shows its length and its SHA-256 instead.</summary>
/// <param name="keyProperty">The property of the same object that holds the key.</param>
[AttributeUsage(AttributeTargets.Property)]
public sealed class NotLoggedWhenKeyAttribute(string keyProperty, params string[] keys) : Attribute
{
    public string KeyProperty { get; } = keyProperty;

    public IReadOnlyList<string> Keys { get; } = keys;
}
