namespace Squid.Message.Models.Plans;

/// <summary>
/// An operation of a plan bound to its Mediator message the way its canonical route binds it. <c>HttpMethod</c> is the route's method and
/// <c>ResponseType</c> what the message's handler answers (null when it answers nothing). <c>RouteProperties</c> are the message properties
/// route values were merged into. <c>References</c> are the fields that refer to an earlier result and hold a placeholder. <c>ReadCounterpart</c>
/// is the canonical read on the same route, bound with the same route values; null when there is none.
/// </summary>
public sealed record BoundOperation(object Message, string HttpMethod, Type ResponseType, IReadOnlyList<string> RouteProperties, IReadOnlyList<PlanReferenceSite> References, BoundOperation ReadCounterpart = null)
{
    public bool Creates => string.Equals(HttpMethod, "POST", StringComparison.OrdinalIgnoreCase);

    public bool Deletes => string.Equals(HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A field of an operation that refers to an earlier result, by its JSON pointer (in the message once bound), and what it refers to.</summary>
public sealed record PlanReferenceSite(string Field, string Ref, string Path);
