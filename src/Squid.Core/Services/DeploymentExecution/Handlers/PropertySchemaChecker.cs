using System.Text.Json;
using Squid.Message.Models.Deployments.ActionTypes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>One place a value disagrees with its <see cref="PropertySchema"/>: a JSON pointer into the value ("" for its root) and what is wrong there.</summary>
internal sealed record SchemaViolation(string Pointer, string Message);

/// <summary>
/// Checks a parsed JSON value, or the root of each YAML document, against a <see cref="PropertySchema"/>. A string that holds a
/// <c>#{Variable}</c> is only known at deploy time, so its enum is not checked; its type still is (an expanded string stays a string).
/// Messages never quote a value, only keys and the shape expected, so a secret's value is never repeated.
/// </summary>
internal static class PropertySchemaChecker
{
    /// <summary>
    /// The most violations collected from one value: a bound on the work, not on what is shown. Every violation up to it is returned, so a
    /// caller comparing two values' violations (tolerating what a stored step already had) compares all of them; callers cap what they show.
    /// </summary>
    internal const int MaxCollected = 1000;

    private const string Variable = "#{";

    internal static IReadOnlyList<SchemaViolation> CheckJson(PropertySchema schema, JsonElement value)
    {
        var violations = new List<SchemaViolation>();

        Check(schema, value, string.Empty, violations);

        return violations.Take(MaxCollected).ToList();
    }

    /// <summary>The root of each YAML document against the schema's type: a mapping is an object, a sequence an array, a scalar a string.</summary>
    internal static IReadOnlyList<SchemaViolation> CheckYamlRoots(PropertySchema schema, string yaml)
    {
        if (schema.Type == null) return [];

        var violations = new List<SchemaViolation>();
        var parser = new Parser(new StringReader(yaml));
        var document = -1;
        var atRoot = false;

        try
        {
            while (parser.MoveNext())
            {
                if (parser.Current is DocumentStart) { document++; atRoot = true; continue; }

                if (!atRoot) continue;

                atRoot = false;

                if (YamlKind(parser.Current) is { } kind && kind != schema.Type) violations.Add(new SchemaViolation($"document {document + 1}", $"expected {Article(schema.Type)}, not {Article(kind)}."));
            }
        }
        catch (YamlException)
        {
            return [];
        }

        return violations.Take(MaxCollected).ToList();
    }

    private static string YamlKind(ParsingEvent current) => current switch
    {
        MappingStart => PropertySchemas.Object,
        SequenceStart => PropertySchemas.Array,
        Scalar { Value: { Length: > 0 } } => PropertySchemas.String,
        _ => null
    };

    // ── JSON ────────────────────────────────────────────────────────────────

    private static void Check(PropertySchema schema, JsonElement value, string pointer, List<SchemaViolation> violations)
    {
        if (violations.Count >= MaxCollected) return;

        if (schema.AnyOf is { Count: > 0 }) CheckAnyOf(schema.AnyOf, value, pointer, violations);

        if (schema.Type != null && !IsOfType(schema.Type, value))
        {
            violations.Add(new SchemaViolation(pointer, $"expected {Article(schema.Type)}, not {Article(KindOf(value))}.{QuotedVariableHint(schema.Type, value)}"));
            return;
        }

        CheckEnum(schema, value, pointer, violations);
        CheckMinLength(schema, value, pointer, violations);
        CheckObject(schema, value, pointer, violations);
        CheckItems(schema, value, pointer, violations);
    }

    // When no alternative is of the value's kind, the kinds expected; otherwise the violations of the alternative closest to the value (fewest
    // violations, the first on a tie), so the answer says how to fix it.
    private static void CheckAnyOf(IReadOnlyList<PropertySchema> alternatives, JsonElement value, string pointer, List<SchemaViolation> violations)
    {
        var results = alternatives.Select(a => (Alternative: a, Found: Violations(a, value, pointer))).ToList();

        if (results.Any(r => r.Found.Count == 0)) return;

        if (alternatives.All(a => a.Type != null && !IsOfType(a.Type, value)))
            violations.Add(new SchemaViolation(pointer, $"expected {string.Join(" or ", alternatives.Select(a => Article(a.Type)).Distinct())}, not {Article(KindOf(value))}."));
        else
            violations.AddRange(results.OrderBy(r => r.Found.Count).First().Found);
    }

    private static List<SchemaViolation> Violations(PropertySchema schema, JsonElement value, string pointer)
    {
        var found = new List<SchemaViolation>();

        Check(schema, value, pointer, found);

        return found;
    }

    private static void CheckEnum(PropertySchema schema, JsonElement value, string pointer, List<SchemaViolation> violations)
    {
        if (schema.Enum is not { Count: > 0 } || value.ValueKind is not (JsonValueKind.String or JsonValueKind.True or JsonValueKind.False)) return;

        if (value.ValueKind == JsonValueKind.String && (value.GetString() ?? string.Empty).Contains(Variable, StringComparison.Ordinal)) return;

        if (!schema.Enum.Any(e => EnumMatches(e, value, schema.CaseInsensitive))) violations.Add(new SchemaViolation(pointer, $"must be one of {string.Join(", ", schema.Enum.Select(EnumText))}."));
    }

    private static bool EnumMatches(object expected, JsonElement value, bool caseInsensitive) => expected switch
    {
        bool flag => value.ValueKind == (flag ? JsonValueKind.True : JsonValueKind.False),
        string text => value.ValueKind == JsonValueKind.String && string.Equals(text, value.GetString(), caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
        _ => false
    };

    private static string EnumText(object value) => value is bool flag ? (flag ? "true" : "false") : value?.ToString();

    private static void CheckMinLength(PropertySchema schema, JsonElement value, string pointer, List<SchemaViolation> violations)
    {
        if (schema.MinLength is not { } min || value.ValueKind != JsonValueKind.String || (value.GetString() ?? string.Empty).Length >= min) return;

        violations.Add(new SchemaViolation(pointer, min == 1 ? "must not be empty." : $"needs at least {min} characters."));
    }

    private static void CheckObject(PropertySchema schema, JsonElement value, string pointer, List<SchemaViolation> violations)
    {
        if (value.ValueKind != JsonValueKind.Object) return;

        var comparer = schema.CaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var declared = schema.Properties == null ? null : new Dictionary<string, PropertySchema>(schema.Properties, comparer);

        foreach (var property in value.EnumerateObject())
            CheckMember(schema, declared, property, $"{pointer}/{Escape(property.Name)}", violations);

        foreach (var key in schema.Required ?? [])
        {
            if (!value.EnumerateObject().Any(p => comparer.Equals(p.Name, key) && p.Value.ValueKind != JsonValueKind.Null)) violations.Add(new SchemaViolation(pointer, $"needs '{key}'."));
        }
    }

    private static void CheckMember(PropertySchema schema, Dictionary<string, PropertySchema> declared, JsonProperty property, string pointer, List<SchemaViolation> violations)
    {
        if (property.Value.ValueKind == JsonValueKind.Null) return;

        if (declared != null && declared.TryGetValue(property.Name, out var member)) { Check(member, property.Value, pointer, violations); return; }

        if (schema.Values != null) { Check(schema.Values, property.Value, pointer, violations); return; }

        if (declared != null && !schema.Open) violations.Add(new SchemaViolation(pointer, $"is not a key this object takes.{Suggestion(property.Name, declared.Keys)}"));
    }

    private static void CheckItems(PropertySchema schema, JsonElement value, string pointer, List<SchemaViolation> violations)
    {
        if (schema.Items == null || value.ValueKind != JsonValueKind.Array) return;

        var index = 0;

        foreach (var item in value.EnumerateArray()) Check(schema.Items, item, $"{pointer}/{index++}", violations);
    }

    private static bool IsOfType(string type, JsonElement value) => type switch
    {
        PropertySchemas.Object => value.ValueKind == JsonValueKind.Object,
        PropertySchemas.Array => value.ValueKind == JsonValueKind.Array,
        PropertySchemas.String => value.ValueKind == JsonValueKind.String,
        PropertySchemas.Integer => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        PropertySchemas.Number => value.ValueKind == JsonValueKind.Number,
        PropertySchemas.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => true
    };

    // "#{Port}" where a number goes stays a string after expansion: the variable has to stand unquoted in the JSON.
    private static string QuotedVariableHint(string expected, JsonElement value) => expected is PropertySchemas.Integer or PropertySchemas.Number or PropertySchemas.Boolean && value.ValueKind == JsonValueKind.String && (value.GetString() ?? string.Empty).Contains(Variable, StringComparison.Ordinal) ? " Write the variable without quotes." : string.Empty;

    private static string KindOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => PropertySchemas.Object,
        JsonValueKind.Array => PropertySchemas.Array,
        JsonValueKind.String => PropertySchemas.String,
        JsonValueKind.Number => value.TryGetInt64(out _) ? PropertySchemas.Integer : PropertySchemas.Number,
        JsonValueKind.True or JsonValueKind.False => PropertySchemas.Boolean,
        _ => "null"
    };

    private static string Article(string kind) => kind switch
    {
        PropertySchemas.Object or PropertySchemas.Array or PropertySchemas.Integer => $"an {kind}",
        "null" => "null",
        _ => $"a {kind}"
    };

    private static string Suggestion(string name, IEnumerable<string> candidates) => NearestName.Of(name, candidates) is { } nearest ? $" Did you mean '{nearest}'?" : string.Empty;

    // RFC 6901: '~' and '/' in a key are escaped in a pointer.
    private static string Escape(string key) => key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
