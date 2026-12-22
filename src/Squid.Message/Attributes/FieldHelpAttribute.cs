namespace Squid.Message.Attributes;

/// <summary>
/// What a field of a resource type holds, for people and AI agents reading the resource type catalog: <see cref="Help"/> is one imperative line,
/// <see cref="Example"/> a value of the right shape (never on a secret field: a secret's example is always a <c>{"$secret": "new"}</c> marker).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Class)]
public sealed class FieldHelpAttribute(string help) : Attribute
{
    public const int MaxLength = 160;

    public string Help { get; } = help;

    public string Example { get; init; }
}
