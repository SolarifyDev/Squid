using System.Text.Json;
using System.Text.Json.Serialization;

namespace Squid.Api.Mcp;

/// <summary>
/// The JSON of MCP tool results and arguments: the web defaults the REST API uses, with enums as their names, which models read far more
/// reliably than numbers. Arguments are read with the same options, so an enum argument may be a name or a number. REST JSON is unchanged.
/// </summary>
public static class McpJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
}
