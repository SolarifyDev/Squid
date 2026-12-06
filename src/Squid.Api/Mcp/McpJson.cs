using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Squid.Api.Mcp;

/// <summary>
/// The JSON of MCP tool results and arguments: the web defaults the REST API uses, with enums as their names, which models read far more
/// reliably than numbers. Arguments are read with the same options, so an enum argument may be a name or a number. A field error, plan issue or
/// warning also carries the JSON pointer of its field (<see cref="McpFieldPaths"/>). REST JSON is unchanged.
/// </summary>
public static class McpJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() }, TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { McpFieldPaths.AddPath } } };
}
