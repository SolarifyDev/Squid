namespace Squid.Message.Attributes;

/// <summary>
/// Marks a property whose value is a secret only on objects where the named bool property of the same object is true: a variable's
/// <c>Value</c> when its <c>IsSensitive</c> is set. Wherever such a value is shown back (a plan's diff), it is left out like a <see cref="SecretFieldAttribute"/> field.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SecretWhenAttribute(string flagProperty) : Attribute
{
    public string FlagProperty { get; } = flagProperty;
}
