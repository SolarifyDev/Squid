namespace Squid.Message.Attributes;

/// <summary>
/// The public one-sentence description of a Mediator message: what sending it does, in the imperative, for people and AI agents reading the
/// API (it becomes the OpenAPI operation summary). It is the only description published, so it carries no internal notes or history.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class MessageSummaryAttribute(string summary) : Attribute
{
    public const int MaxLength = 100;

    public string Summary { get; } = summary;
}
