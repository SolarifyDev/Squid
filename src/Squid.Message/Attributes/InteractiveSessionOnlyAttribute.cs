namespace Squid.Message.Attributes;

/// <summary>
/// Only a person signed in interactively may send this command: a JWT session, with no API key of any kind on the call and not through an
/// AI-agent entry. Every other caller, a person using their own API key included, is refused with 403 <c>InteractiveSessionRequired</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class InteractiveSessionOnlyAttribute : Attribute
{
}
