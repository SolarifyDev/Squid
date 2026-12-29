using System.Text.Json;
using Squid.Message.Attributes;

namespace Squid.Message.Models.Plans;

/// <summary>
/// One operation of a plan: the OpenAPI <see cref="OperationId"/> of a canonical command route, its route values and its body. Any value of
/// <see cref="RouteValues"/> or <see cref="Body"/> may be a reference <c>{ "$ref": "&lt;ref&gt;", "path": "&lt;JSON pointer&gt;" }</c> to the
/// result of an earlier operation of the same plan.
/// </summary>
public class PlanOperationDto
{
    public string Ref { get; set; }

    public string OperationId { get; set; }

    public Dictionary<string, JsonElement> RouteValues { get; set; }

    /// <summary>Not logged: it is JSON without a type, so nothing in it can say that it is a secret. Each operation that is applied is logged as its own message, which can.</summary>
    [NotLogged]
    public JsonElement? Body { get; set; }
}
