namespace Squid.Message.Attributes;

/// <summary>
/// A person must send this command: a call from an AI agent (an AiAgent API key, the MCP endpoint, the in-product assistant) is refused with 403
/// <c>HumanOnlyOperation</c>, whatever its permissions. Every other caller, API keys used by CI included, is unaffected.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class HumanOnlyAttribute : Attribute
{
}
