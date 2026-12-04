namespace Squid.Message.Attributes;

/// <summary>
/// One line naming where to look before sending the message, for an AI agent describing the operation (its <c>see</c>): the operations or MCP
/// tools that describe its input. Optional; most messages need none.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class SeeAlsoAttribute(string hint) : Attribute
{
    public const int MaxLength = 200;

    public string Hint { get; } = hint;
}
