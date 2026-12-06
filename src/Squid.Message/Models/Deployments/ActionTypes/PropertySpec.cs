using System.Text.Json.Serialization;
using Squid.Message.Enums.Deployments;

namespace Squid.Message.Models.Deployments.ActionTypes;

/// <summary>
/// One property an action type reads: an action property unless <see cref="Location"/> says otherwise. Every property accepts <c>#{Variable}</c> references (they are expanded before the handler
/// reads them). Fields left at their default are omitted from the JSON to keep the catalog terse.
/// </summary>
public record PropertySpec
{
    /// <summary>The property's key, or, for a field (<see cref="Location"/>), its JSON name.</summary>
    public string Key { get; init; }

    /// <summary>Where the property is written; left out for an action property, which every type-specific property is.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public PropertyLocation Location { get; init; }

    public ActionPropertyType Type { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public PropertyRequirement Required { get; init; }

    /// <summary>For <see cref="PropertyRequirement.When"/>: <c>&lt;Key&gt;=&lt;Value&gt;</c>, evaluated with the other key's default when it is unset.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string RequiredWhen { get; init; }

    /// <summary>The value the backend uses when the property is unset; null when unset means "do nothing" or has no safe default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Default { get; init; }

    /// <summary>The values the backend accepts; null when any value is passed through.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PropertyAllowedValue> AllowedValues { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Secret { get; init; }

    /// <summary>One imperative line, at most 160 characters.</summary>
    public string Help { get; init; }

    /// <summary>Legacy keys the backend still reads when this key is unset; null when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string> Aliases { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Deprecated { get; init; }

    /// <summary>The shape of a Json or Yaml value, as its reader parses it; null for every other type.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(PropertySchemaJsonConverter))]
    public PropertySchema JsonSchema { get; init; }
}

public record PropertyAllowedValue
{
    public string Value { get; init; }

    /// <summary>A display name when it differs from <see cref="Value"/>; null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Label { get; init; }
}
