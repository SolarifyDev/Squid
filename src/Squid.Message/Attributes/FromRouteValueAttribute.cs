namespace Squid.Message.Attributes;

/// <summary>
/// Names the route value that fills this property when the message is bound on a canonical route, for a property whose name differs from
/// the route parameter (e.g. <c>Ids</c> filled from <c>{id}</c>). A route value always replaces what the body or query string gave the
/// property, and a single value assigned to a collection property becomes a one-element collection.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class FromRouteValueAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}
