using System.Text.Json.Nodes;
using Squid.Core.Services.Plans;
using Squid.Message.Models.ResourceTypes;

namespace Squid.Core.Services.ResourceTypes;

/// <summary>Every resource type catalog of this assembly, by kind, and the lookups and shapes all of them share.</summary>
public static class ResourceTypeCatalogs
{
    public const string StringType = "string";

    public const string IntegerType = "integer";

    public const string BooleanType = "boolean";

    private static readonly IReadOnlyDictionary<string, IResourceTypeCatalog> ByKind = Discover();

    public static IEnumerable<IResourceTypeCatalog> All => ByKind.Values;

    public static IResourceTypeCatalog Find(string kind) => kind != null && ByKind.TryGetValue(kind, out var catalog) ? catalog : null;

    /// <summary>The type <paramref name="name"/> names (its name or an alias, ignoring case); null when none does.</summary>
    public static ResourceTypeDto FindType(IResourceTypeCatalog catalog, string name) => catalog?.Types.FirstOrDefault(t => SpellingIn(t, name) != null);

    /// <summary>How the catalog spells <paramref name="name"/> (the type's name or the alias it matches, ignoring case); null when no type has it.</summary>
    public static string CanonicalSpelling(IResourceTypeCatalog catalog, string name) => catalog?.Types.Select(t => SpellingIn(t, name)).FirstOrDefault(s => s != null);

    private static string SpellingIn(ResourceTypeDto type, string name) => string.IsNullOrEmpty(name) ? null : (type.Aliases ?? []).Prepend(type.Type).FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The field <paramref name="name"/> (ignoring case) the type reads in the object <paramref name="location"/> (null: the body itself).</summary>
    public static ResourceFieldSpec FindField(ResourceTypeDto type, string location, string name) => type?.Fields.FirstOrDefault(f => string.Equals(f.In, location, StringComparison.OrdinalIgnoreCase) && string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The marker that asks a person for a secret field's value: what a secret field's example is.</summary>
    public static JsonObject SecretMarker(string label) => new() { [PlanSecrets.SecretProperty] = PlanSecrets.New, [PlanSecrets.LabelProperty] = label };

    /// <summary>A create body of the type: its name in the discriminator, then every field that has an example (a secret one only when required), at its location.</summary>
    public static JsonObject Example(string discriminator, JsonNode value, IEnumerable<ResourceFieldSpec> fields)
    {
        var body = new JsonObject { [discriminator] = value?.DeepClone() };

        foreach (var field in fields.Where(f => f.Example != null && (f.Required || !f.Secret))) LocationOf(body, field.In)[field.Name] = field.Example.DeepClone();

        return body;
    }

    private static JsonObject LocationOf(JsonObject body, string location)
    {
        if (location == null) return body;

        if (body[location] is not JsonObject inner) body[location] = inner = new JsonObject();

        return inner;
    }

    private static IReadOnlyDictionary<string, IResourceTypeCatalog> Discover() => typeof(IResourceTypeCatalog).Assembly.GetTypes()
        .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IResourceTypeCatalog).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) != null)
        .Select(t => (IResourceTypeCatalog)Activator.CreateInstance(t))
        .ToDictionary(c => c.Kind, StringComparer.OrdinalIgnoreCase);
}
