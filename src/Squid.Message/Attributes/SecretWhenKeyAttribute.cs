namespace Squid.Message.Attributes;

/// <summary>
/// Marks a step action property's value, which is a secret only on objects whose key (the named string property of the same object) the action
/// type catalog declares Secret: an IIS application pool password, a PFX, a Windows Service password, a Kubernetes Secret's data. Such a value is
/// stored encrypted, read back masked, left out wherever it is shown back (a log, a plan's diff) and may be a <c>{"$secret": …}</c> in a plan.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SecretWhenKeyAttribute(string keyProperty) : Attribute
{
    public string KeyProperty { get; } = keyProperty;
}
