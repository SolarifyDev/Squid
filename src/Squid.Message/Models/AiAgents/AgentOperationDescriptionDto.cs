using System.Text.Json;
using System.Text.Json.Serialization;

namespace Squid.Message.Models.AiAgents;

/// <summary>
/// Everything an AI agent needs to call one operation: the operation, its route parameters, the input it binds (its message, without the
/// properties the route fills) and the <c>data</c> its answer carries, as JSON Schemas with every reference inlined (deep or self-referencing
/// nesting is cut off and marked <c>x-squid-truncated</c>; a secret is marked <c>x-squid-secret</c>), the permissions it needs, whether it works
/// inside a space, and an example call to edit.
/// <para>
/// <see cref="InputLocation"/> says where a REST caller sends the input: <see cref="QueryInput"/> for a GET or DELETE, whose route binds every
/// top-level property of <see cref="InputSchema"/> from the query string (a body would be ignored), and <see cref="BodyInput"/> otherwise, a
/// JSON body. A plan operation (and the MCP tools) always carries it as its <c>body</c> object, wherever the route reads it from.
/// </para>
/// </summary>
public class AgentOperationDescriptionDto
{
    public const string QueryInput = "query";

    public const string BodyInput = "body";

    public AgentOperationDto Operation { get; set; }

    public List<AgentRouteParameterDto> RouteParameters { get; set; } = new();

    public string InputLocation { get; set; }

    public JsonElement? InputSchema { get; set; }

    /// <summary>The schema of the answer's <c>data</c>; null when the answer carries none.</summary>
    public JsonElement? DataSchema { get; set; }

    public List<AgentPermissionDto> Permissions { get; set; } = new();

    public AgentSpaceScopeDto Space { get; set; }

    public AgentOperationExampleDto Example { get; set; }

    /// <summary>Where to look before calling it (the operations or MCP tools that describe its input); null when there is nothing to add.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string See { get; set; }
}

public class AgentRouteParameterDto
{
    public string Name { get; set; }

    public JsonElement Schema { get; set; }
}

/// <summary>
/// A permission the operation needs and its scope. <see cref="UnlessSelf"/> and <see cref="UnlessNamed"/> describe when it is waived.
/// <see cref="InRunbookContext"/> names the permission used instead for a Runbook process.
/// </summary>
public class AgentPermissionDto
{
    public string Name { get; set; }

    public string Scope { get; set; }

    public bool UnlessSelf { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string UnlessNamed { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string InRunbookContext { get; set; }
}

/// <summary>Whether the operation works inside a space, named in the <see cref="Header"/> header (or a <c>spaceId</c> in the body), and whether one is required.</summary>
public class AgentSpaceScopeDto
{
    public bool Scoped { get; set; }

    public string Header { get; set; }

    public bool Required { get; set; }
}

/// <summary>A call of the operation to start from: its route values, and its input, sent where <see cref="InputLocation"/> says (a plan operation carries it as its <c>body</c>).</summary>
public class AgentOperationExampleDto
{
    public Dictionary<string, JsonElement> RouteValues { get; set; } = new();

    public string InputLocation { get; set; }

    public JsonElement? Input { get; set; }
}
