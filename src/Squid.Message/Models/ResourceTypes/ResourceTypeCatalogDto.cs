using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Squid.Message.Models.ResourceTypes;

/// <summary>
/// The types one kind of resource can be created as (account types, feed types): what <see cref="Discriminator"/> takes for each, and the fields
/// each type reads, which are required and which are secret.
/// </summary>
public class ResourceTypeCatalogDto
{
    public string Kind { get; set; }

    public string Summary { get; set; }

    /// <summary>The JSON name of the field that names the type in a create or update (<c>accountType</c>, <c>feedType</c>).</summary>
    public string Discriminator { get; set; }

    public List<ResourceTypeDto> Types { get; set; }
}

public class ResourceTypeDto
{
    /// <summary>The type's name.</summary>
    public string Type { get; set; }

    /// <summary>What <see cref="ResourceTypeCatalogDto.Discriminator"/> is sent as for this type (an account type's number, a feed type's text).</summary>
    public JsonNode Value { get; set; }

    public string Summary { get; set; }

    /// <summary>Other spellings the server reads as this type (feeds made before the catalog, imported ones); a new resource uses <see cref="Value"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> Aliases { get; set; }

    public List<ResourceFieldSpec> Fields { get; set; }

    /// <summary>This type's part of a create body (add the rest, a name for one): plain fields with example values, each required secret field a <c>{"$secret": "new"}</c> marker.</summary>
    public JsonObject Example { get; set; }
}

/// <summary>One field a resource type reads. A secret field never takes a value written out by an AI agent, only a <c>{"$secret": …}</c> marker.</summary>
public class ResourceFieldSpec
{
    /// <summary>The field's JSON name.</summary>
    public string Name { get; set; }

    /// <summary>The JSON name of the object it is written in (<c>credentials</c>, <c>properties</c>); left out for a field of the body itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string In { get; set; }

    /// <summary><c>string</c>, <c>integer</c> or <c>boolean</c> (an object's property values are sent as text either way).</summary>
    public string Type { get; set; }

    public bool Required { get; set; }

    public bool Secret { get; set; }

    public string Help { get; set; }

    /// <summary>A value of the right shape; for a secret field, the marker that asks a person for it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode Example { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Default { get; set; }

    /// <summary>Stored and shown by Squid's pages, but nothing on the server reads it yet: setting it changes no behaviour.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Informational { get; set; }
}
