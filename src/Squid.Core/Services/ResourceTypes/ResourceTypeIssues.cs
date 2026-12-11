using System.Text.Json.Nodes;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Models.ResourceTypes;
using Squid.Message.Response;

namespace Squid.Core.Services.ResourceTypes;

/// <summary>
/// What a create or edit does not match in its catalog: no type named (unless an edit that sends none of the type's objects), a type not in the
/// catalog (its exact name or an alias), a member of a typed object that is not a field of the type, a value of the wrong shape, and, on a
/// create, a required field left out or empty. Each issue names its field as the message's validation errors do (<c>Credentials.secretKey</c>).
/// </summary>
public static class ResourceTypeIssues
{
    public static IReadOnlyList<SquidWarning> Of(ResourceTypeSubject subject)
    {
        if (subject?.Catalog is not { } catalog) return [];

        if (subject.Type == null) return NoTypeNamed(subject);

        if (ResourceTypeCatalogs.FindType(catalog, subject.Type) is not { } type) return [UnknownType(subject)];

        return MemberIssues(subject, type).Concat(subject.Edit ? [] : MissingRequired(subject, type)).ToList();
    }

    // ── Type ────────────────────────────────────────────────────────────────

    private static IReadOnlyList<SquidWarning> NoTypeNamed(ResourceTypeSubject subject)
    {
        if (subject.Edit && subject.ShapedLocations.All(l => subject.Body[l] == null)) return [];

        return [Issue(subject.Catalog.Discriminator, null, $"Name the type in {subject.Catalog.Discriminator}: one of {TypeList(subject.Catalog)}")];
    }

    private static SquidWarning UnknownType(ResourceTypeSubject subject)
    {
        var catalog = subject.Catalog;
        var nearest = NearestName.Of(subject.Type, catalog.Types.SelectMany(t => (t.Aliases ?? []).Prepend(t.Type)));
        var hint = nearest == null ? string.Empty : $" Did you mean '{nearest}'?";

        return Issue(catalog.Discriminator, null, $"'{subject.Type}' is not a known {catalog.Discriminator}; use one of: {TypeList(catalog)}.{hint}");
    }

    private static string TypeList(IResourceTypeCatalog catalog) => string.Join(", ", catalog.Types.Select(t => t.Type));

    // ── Members ─────────────────────────────────────────────────────────────

    private static IEnumerable<SquidWarning> MemberIssues(ResourceTypeSubject subject, ResourceTypeDto type)
    {
        foreach (var location in subject.ShapedLocations)
        {
            if (subject.Body[location] is not JsonObject members) continue;

            foreach (var (name, value) in members) if (MemberIssue(type, location, name, value) is { } issue) yield return issue;
        }
    }

    private static SquidWarning MemberIssue(ResourceTypeDto type, string location, string name, JsonNode value)
    {
        if (ResourceTypeCatalogs.FindField(type, location, name) is not { } field) return Issue(Field(location, name), name, UnknownMember(type, location, name));

        return ShapeIssue(field, value) is { } wrong ? Issue(Field(location, name), name, wrong) : null;
    }

    private static string UnknownMember(ResourceTypeDto type, string location, string name)
    {
        var names = type.Fields.Where(f => string.Equals(f.In, location, StringComparison.OrdinalIgnoreCase)).Select(f => f.Name).ToList();
        var nearest = NearestName.Of(name, names);
        var known = names.Count == 0 ? $"{type.Type} takes none" : $"{type.Type} takes {string.Join(", ", names)}";

        return $"{name} is not a field of {location} for {type.Type}; {known}.{(nearest == null ? string.Empty : $" Did you mean '{nearest}'?")}";
    }

    // Values come as text (an object's members) or null; a number or flag must parse as one.
    private static string ShapeIssue(ResourceFieldSpec field, JsonNode value)
    {
        if (value == null) return null;

        if (value is not JsonValue text || !text.TryGetValue<string>(out var raw)) return $"{field.Name} takes text";

        if (raw.Length == 0) return null;

        if (field.Type == ResourceTypeCatalogs.IntegerType && !int.TryParse(raw, out _)) return $"{field.Name} takes a whole number, not '{raw}'";

        return field.Type == ResourceTypeCatalogs.BooleanType && !bool.TryParse(raw, out _) ? $"{field.Name} takes true or false, not '{raw}'" : null;
    }

    // ── Required ────────────────────────────────────────────────────────────

    private static IEnumerable<SquidWarning> MissingRequired(ResourceTypeSubject subject, ResourceTypeDto type) => type.Fields.Where(f => f.Required && IsEmpty(ValueOf(subject.Body, f))).Select(f => Issue(Field(f.In, f.Name), f.Name, $"{f.Name} is required for {type.Type}"));

    private static JsonNode ValueOf(JsonObject body, ResourceFieldSpec field)
    {
        var owner = field.In == null ? body : body[field.In] as JsonObject;

        return owner?.FirstOrDefault(p => string.Equals(p.Key, field.Name, StringComparison.OrdinalIgnoreCase)).Value;
    }

    private static bool IsEmpty(JsonNode value) => value == null || (value is JsonValue text && text.TryGetValue<string>(out var raw) && string.IsNullOrWhiteSpace(raw));

    // ── Naming ──────────────────────────────────────────────────────────────

    // A member of a typed object is named like a map key (Credentials[secretKey], Properties[ApiVersion]), so its JSON pointer keeps its spelling.
    private static string Field(string location, string name) => location == null ? Pascal(name) : $"{Pascal(location)}[{name}]";

    private static string Pascal(string name) => string.IsNullOrEmpty(name) ? name : char.ToUpperInvariant(name[0]) + name[1..];

    private static SquidWarning Issue(string field, string key, string message) => new(Pascal(field), key, message);
}
