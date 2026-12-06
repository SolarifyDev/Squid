using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Api.Mcp;

/// <summary>
/// The field a problem is about, as an agent writes it: validation names fields by their C# path (<c>Step.Actions[0].Properties[2].PropertyName</c>),
/// while an agent sends camelCase JSON. Over MCP only, every field error, plan issue and warning also carries <c>path</c>, the RFC 6901 JSON
/// pointer to that field in the input the agent sent (<c>/step/actions/0/properties/2/propertyName</c>; a field that already is a pointer, such as
/// a reference's <c>/body/…</c>, is kept as it is). REST answers stay as they are: the UI reads <c>field</c>.
/// </summary>
public static class McpFieldPaths
{
    public const string PathProperty = "path";

    private static readonly Regex Segment = new(@"([^.\[\]]+)|\[([^\]]*)\]", RegexOptions.Compiled);

    private static readonly IReadOnlyDictionary<Type, Func<object, string>> FieldOf = new Dictionary<Type, Func<object, string>>
    {
        [typeof(SquidFieldError)] = o => ((SquidFieldError)o).Field,
        [typeof(SquidWarning)] = o => ((SquidWarning)o).Field,
        [typeof(PlanIssueDto)] = o => ((PlanIssueDto)o).Field
    };

    /// <summary>The JSON pointer of <paramref name="field"/>; null when there is no field.</summary>
    public static string Of(string field)
    {
        if (field == null || field.StartsWith('/')) return field;

        return string.Concat(Segments(field).Select(s => "/" + s.Replace("~", "~0").Replace("/", "~1")));
    }

    /// <summary>A <see cref="JsonTypeInfo"/> modifier: adds <c>path</c> to each type that names a field, written when the field is set.</summary>
    public static void AddPath(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object || !FieldOf.TryGetValue(info.Type, out var field)) return;

        var path = info.CreateJsonPropertyInfo(typeof(string), PathProperty);

        path.Get = o => Of(field(o));
        path.ShouldSerialize = (_, value) => value != null;
        info.Properties.Add(path);
    }

    // "Step.Actions[0].Properties[2]" → step, actions, 0, properties, 2: a member is camelCased as the JSON is, an index or key is kept.
    private static IEnumerable<string> Segments(string field) => Segment.Matches(field).Select(m => m.Groups[1].Success ? JsonNamingPolicy.CamelCase.ConvertName(m.Groups[1].Value) : m.Groups[2].Value.Trim('"', '\''));
}
