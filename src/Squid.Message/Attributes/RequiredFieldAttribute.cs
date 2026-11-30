namespace Squid.Message.Attributes;

/// <summary>
/// Marks a property that must have a value for the containing settings to work (for example the token of a token account).
/// Checked when a whole new set of values is supplied, such as when an account changes type.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class RequiredFieldAttribute : Attribute
{
}
