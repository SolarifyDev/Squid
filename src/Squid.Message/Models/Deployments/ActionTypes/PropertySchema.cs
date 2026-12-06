using System.Text.Json.Serialization;

namespace Squid.Message.Models.Deployments.ActionTypes;

/// <summary>
/// The shape of a Json or Yaml property's value, as the JSON Schema subset <c>type</c>, <c>description</c>, <c>enum</c>, <c>minLength</c>,
/// <c>properties</c>, <c>required</c>, <c>additionalProperties</c>, <c>items</c>, <c>anyOf</c> and <c>$defs</c>/<c>$ref</c>, plus
/// <c>caseInsensitive</c>: the keys of an object, or the string values of an enum, are matched without regard to case because that is how their
/// reader matches them. An object that lists <see cref="Properties"/> takes no other key (<c>additionalProperties: false</c>) unless
/// <see cref="Open"/>; a null property value means the property is unset. Of a Yaml property only the root of each document is checked.
/// Written as JSON by <see cref="PropertySchemaJsonConverter"/>, which puts each <see cref="Definition"/> once under <c>$defs</c>.
/// </summary>
public record PropertySchema
{
    /// <summary>object, array, string, integer, number or boolean; null when <see cref="AnyOf"/> says it, or any value is taken.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Type { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Description { get; init; }

    /// <summary>The values taken: strings, or booleans (true, false); null when any value of the type is taken.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<object> Enum { get; init; }

    /// <summary>For a string: the fewest characters it may have (1: not empty); null for no minimum.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MinLength { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, PropertySchema> Properties { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string> Required { get; init; }

    /// <summary>The schema of every value of a map (an object whose keys are free), written as <c>additionalProperties</c>; null otherwise.</summary>
    [JsonIgnore]
    public PropertySchema Values { get; init; }

    /// <summary>True when an object with <see cref="Properties"/> also takes keys it does not list (they are passed through as they are); otherwise it is written with <c>additionalProperties: false</c>.</summary>
    [JsonIgnore]
    public bool Open { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PropertySchema Items { get; init; }

    /// <summary>The value matches at least one of these.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PropertySchema> AnyOf { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CaseInsensitive { get; init; }

    /// <summary>A name for a shape used in more than one place: written once under the root's <c>$defs</c> and referred to by <c>$ref</c>.</summary>
    [JsonIgnore]
    public string Definition { get; init; }
}
