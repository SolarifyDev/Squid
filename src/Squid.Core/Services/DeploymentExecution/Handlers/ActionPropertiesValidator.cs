using System.Globalization;
using System.Text.Json;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Models.Deployments.Process;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>
/// Checks an action against its type's <see cref="ActionTypeSpec"/>: the one validator every write of a step's actions goes through. It only
/// reports; the caller decides what an issue means (an AI agent's call is refused, anyone else's is saved with a warning).
/// </summary>
public interface IActionPropertiesValidator : ISingletonDependency
{
    /// <summary>
    /// Every way the action differs from its spec, empty when it matches: the type is unknown, an alias or Reserved; a key is not one the type
    /// reads (a step property, <see cref="StepCommonPropertySpecs"/>, is named as one that belongs on the step); a value is not one its reader
    /// accepts; a required key is missing. A value holding a <c>#{Variable}</c> is taken as valid (it is
    /// only known at deploy time). An empty action type is left to the message's own validation. With <paramref name="ignoreValueCase"/>, a bool or
    /// enum value spelled in another case is accepted (the caller then stores it in the declared spelling, <see cref="CanonicalizeValueSpelling"/>).
    /// </summary>
    IReadOnlyList<ActionPropertyIssue> Validate(string actionType, IReadOnlyList<ActionPropertyModel> properties, bool ignoreValueCase);

    /// <summary>The type <paramref name="actionType"/> is another name for (<see cref="ActionTypeSpec.Aliases"/>); otherwise <paramref name="actionType"/> itself.</summary>
    string CanonicalType(string actionType);

    /// <summary>Rewrites each bool and enum value that is a declared value in another case into the declared spelling; a value holding <c>#{</c> is left as it is.</summary>
    void CanonicalizeValueSpelling(string actionType, IReadOnlyList<ActionPropertyModel> properties);
}

public sealed class ActionPropertiesValidator(IActionTypeDescriptorRegistry registry) : IActionPropertiesValidator
{
    private const string Variable = "#{";

    /// <summary>The largest JSON or YAML value parsed: a larger one is not checked (an advisory issue), so a huge value cannot hold up a save.</summary>
    internal const int MaxParsedLength = 256 * 1024;

    /// <summary>The deepest nesting parsed: YAML's parser slows down superlinearly on deep nesting, so a deeper value is refused at that level.</summary>
    internal const int MaxNestingDepth = 64;

    public IReadOnlyList<ActionPropertyIssue> Validate(string actionType, IReadOnlyList<ActionPropertyModel> properties, bool ignoreValueCase)
    {
        if (string.IsNullOrWhiteSpace(actionType)) return [];

        var spec = registry.Find(actionType) ?? registry.FindByAlias(actionType);
        var issues = new List<ActionPropertyIssue>();

        if (TypeIssue(actionType, spec) is { } typeIssue) issues.Add(typeIssue);

        if (spec is not { Status: ActionTypeStatus.Supported }) return issues;

        var values = new ActionValues(spec, properties ?? [], ignoreValueCase);

        issues.AddRange(PropertyIssues(values));
        issues.AddRange(MissingIssues(values));

        return issues;
    }

    public string CanonicalType(string actionType) => registry.Find(actionType) == null && registry.FindByAlias(actionType) is { } spec ? spec.Type : actionType;

    public void CanonicalizeValueSpelling(string actionType, IReadOnlyList<ActionPropertyModel> properties)
    {
        if (string.IsNullOrWhiteSpace(actionType) || (registry.Find(actionType) ?? registry.FindByAlias(actionType)) is not { } spec) return;

        foreach (var property in properties?.Where(p => p?.PropertyValue != null && !p.PropertyValue.Contains(Variable, StringComparison.Ordinal)) ?? [])
        {
            if (Declared(spec, property.PropertyName) is { } declared && DeclaredSpelling(declared, property.PropertyValue) is { } spelling) property.PropertyValue = spelling;
        }
    }

    private static PropertySpec Declared(ActionTypeSpec spec, string key) => spec.Properties.FirstOrDefault(p => p.Key == key || (p.Aliases?.Contains(key) ?? false));

    private static string DeclaredSpelling(PropertySpec spec, string value) => spec.Type switch
    {
        ActionPropertyType.Bool => new[] { ActionPropertySpecs.True, ActionPropertySpecs.False }.FirstOrDefault(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase)),
        ActionPropertyType.Enum => spec.AllowedValues.Select(v => v.Value).FirstOrDefault(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase)),
        _ => null
    };
    // ── Type ────────────────────────────────────────────────────────────────

    private ActionPropertyIssue TypeIssue(string actionType, ActionTypeSpec spec)
    {
        if (spec == null) return TypeIssue($"Unknown action type '{actionType}'.{Suggestion(actionType, SupportedTypes())}");

        if (registry.Find(actionType) == null) return TypeIssue($"'{actionType}' is another name for '{spec.Type}'; send '{spec.Type}'.");

        return spec.Status == ActionTypeStatus.Reserved ? TypeIssue($"'{spec.Type}' is reserved: it has no handler, so a step of this type cannot run.") : null;
    }

    private IEnumerable<string> SupportedTypes() => registry.All.Where(s => s.Status == ActionTypeStatus.Supported).Select(s => s.Type);

    private static ActionPropertyIssue TypeIssue(string message) => new() { Field = "ActionType", Message = message };

    // ── Keys and values ─────────────────────────────────────────────────────

    private static IEnumerable<ActionPropertyIssue> PropertyIssues(ActionValues values)
    {
        for (var i = 0; i < values.Properties.Count; i++)
        {
            foreach (var issue in PropertyIssues(values, values.Properties[i], i)) yield return issue;
        }
    }

    private static IEnumerable<ActionPropertyIssue> PropertyIssues(ActionValues values, ActionPropertyModel property, int index)
    {
        var key = property?.PropertyName;

        if (string.IsNullOrWhiteSpace(key)) return [KeyIssue(index, key, "Give every property a name.")];

        var spec = values.Declared(key);

        if (spec == null) return [KeyIssue(index, key, UnknownKeyMessage(values.Spec, key))];

        var issues = ValueIssue(spec, property.PropertyValue, values.IgnoreValueCase) is { } issue ? [issue] : SchemaIssues(spec, property.PropertyValue);

        return issues.Select(i => i with { Field = $"Properties[{index}].PropertyValue", Key = key });
    }

    private static ActionPropertyIssue KeyIssue(int index, string key, string message) => new() { Field = $"Properties[{index}].PropertyName", Key = key, Message = message };

    private static string UnknownKeyMessage(ActionTypeSpec spec, string key)
    {
        if (StepCommonPropertySpecs.StepPropertyKeys.Contains(key)) return $"{key} is a step property: put it in the step's properties, not the action's.";

        if (spec.Properties.Count == 0) return $"{spec.Type} reads no properties, so not '{key}'.";

        return $"{spec.Type} does not read '{key}'.{Suggestion(key, spec.Properties.Select(p => p.Key))}";
    }

    private static string Suggestion(string name, IEnumerable<string> candidates) => NearestName.Of(name, candidates) is { } nearest ? $" Did you mean '{nearest}'?" : string.Empty;

    private static ActionPropertyIssue ValueIssue(PropertySpec spec, string value, bool ignoreCase)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains(Variable, StringComparison.Ordinal)) return null;

        if (ParseGuardIssue(spec, value) is { } guarded) return guarded;

        if (ignoreCase && DeclaredSpelling(spec, value) != null) return null;

        return IsAccepted(spec, value) ? null : new ActionPropertyIssue { Message = $"{spec.Key} takes {Expected(spec)}{Quoted(spec, value)}." };
    }

    // An issue never quotes a secret's value: it is answered, logged and stored as a warning.
    private static string Quoted(PropertySpec spec, string value) => spec.Secret ? string.Empty : $", not '{value}'";

    // A JSON or YAML value is parsed only when it is small enough, and only as deep as MaxNestingDepth: YAML's parser slows down
    // superlinearly on deep nesting, so the parse stops at the first level past it.
    private static ActionPropertyIssue ParseGuardIssue(PropertySpec spec, string value)
    {
        if (spec.Type is not (ActionPropertyType.Json or ActionPropertyType.Yaml)) return null;

        if (value.Length > MaxParsedLength) return new ActionPropertyIssue { Message = $"{spec.Key} is larger than {MaxParsedLength / 1024} KB, so it was not checked.", Advisory = true };

        return IsTooDeep(spec.Type, value) ? new ActionPropertyIssue { Message = $"{spec.Key} is nested more than {MaxNestingDepth} levels deep; flatten it." } : null;
    }

    private static bool IsTooDeep(ActionPropertyType type, string value) => type == ActionPropertyType.Yaml ? YamlDepthExceeds(value) : JsonDepthExceeds(value);

    private static bool JsonDepthExceeds(string value)
    {
        var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(value), new JsonReaderOptions { MaxDepth = MaxNestingDepth + 2 });

        try
        {
            while (reader.Read())
            {
                if (reader.CurrentDepth > MaxNestingDepth) return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool YamlDepthExceeds(string value)
    {
        var parser = new Parser(new StringReader(value));
        var depth = 0;

        try
        {
            while (parser.MoveNext())
            {
                depth += parser.Current is SequenceStart or MappingStart ? 1 : parser.Current is SequenceEnd or MappingEnd ? -1 : 0;

                if (depth > MaxNestingDepth) return true;
            }

            return false;
        }
        catch (YamlException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the property's reader accepts <paramref name="value"/>. Bools and enum values must be spelled exactly as the spec declares them:
    /// some readers compare them ordinally (<c>ObjectStatusCheck == "True"</c>), so only the declared spelling is understood by every reader.
    /// </summary>
    internal static bool IsAccepted(PropertySpec spec, string value) => spec.Type switch
    {
        ActionPropertyType.Bool => value is ActionPropertySpecs.True or ActionPropertySpecs.False,
        ActionPropertyType.Int => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
        ActionPropertyType.Enum => spec.AllowedValues.Any(v => v.Value == value),
        ActionPropertyType.Json => IsJson(value),
        ActionPropertyType.Yaml => IsYaml(value),
        _ => true
    };

    private static string Expected(PropertySpec spec) => spec.Type switch
    {
        ActionPropertyType.Bool => "True or False",
        ActionPropertyType.Int => "a whole number",
        ActionPropertyType.Enum => $"one of {string.Join(", ", spec.AllowedValues.Select(v => v.Value))}",
        ActionPropertyType.Json => "valid JSON",
        _ => "valid YAML"
    };

    private static bool IsJson(string value)
    {
        try
        {
            using var _ = JsonDocument.Parse(value);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Events only: the parse never builds a document, so aliases are never expanded.
    private static bool IsYaml(string value)
    {
        try
        {
            var parser = new Parser(new StringReader(value));

            while (parser.MoveNext()) { }

            return true;
        }
        catch (YamlException)
        {
            return false;
        }
    }

    // ── Schemas ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Where a Json or Yaml value disagrees with its <see cref="PropertySpec.JsonSchema"/>, one issue per place, each naming a JSON pointer into the
    /// value. Called once the value is known to parse within the size and depth caps; a value holding <c>#{Variable}</c> is checked only when it
    /// still parses (the variable sits inside a string) and within the same caps.
    /// </summary>
    private static IReadOnlyList<ActionPropertyIssue> SchemaIssues(PropertySpec spec, string value)
    {
        if (spec.JsonSchema == null || string.IsNullOrWhiteSpace(value) || value.Length > MaxParsedLength) return [];

        var violations = spec.Type == ActionPropertyType.Yaml ? YamlViolations(spec.JsonSchema, value) : JsonViolations(spec.JsonSchema, value);

        return violations.Select(v => new ActionPropertyIssue { Message = SchemaMessage(spec.Key, v) }).ToList();
    }

    private static IReadOnlyList<SchemaViolation> JsonViolations(PropertySchema schema, string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = MaxNestingDepth });

            return PropertySchemaChecker.CheckJson(schema, document.RootElement);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<SchemaViolation> YamlViolations(PropertySchema schema, string value) => value.Contains(Variable, StringComparison.Ordinal) || YamlDepthExceeds(value) ? [] : PropertySchemaChecker.CheckYamlRoots(schema, value);

    private static string SchemaMessage(string key, SchemaViolation violation) => violation.Pointer.Length == 0 ? $"{key}: {violation.Message}" : $"{key} at {violation.Pointer}: {violation.Message}";

    // ── Required keys ───────────────────────────────────────────────────────

    private static IEnumerable<ActionPropertyIssue> MissingIssues(ActionValues values) => values.Spec.Properties.Where(p => IsRequired(values, p) && !values.IsSet(p)).Select(p => new ActionPropertyIssue { Field = "Properties", Key = p.Key, Message = MissingMessage(values.Spec, p) });

    private static bool IsRequired(ActionValues values, PropertySpec property)
    {
        if (property.Required != PropertyRequirement.When) return property.Required == PropertyRequirement.Always;

        var (key, expected) = ParseCondition(property.RequiredWhen);
        var actual = values.ValueOf(key) ?? values.Spec.Properties.FirstOrDefault(p => p.Key == key)?.Default;

        return actual != null && !actual.Contains(Variable, StringComparison.Ordinal) && string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string MissingMessage(ActionTypeSpec spec, PropertySpec property)
    {
        if (property.Required == PropertyRequirement.Always) return $"{spec.Type} needs {property.Key}.";

        var (key, value) = ParseCondition(property.RequiredWhen);

        return $"{property.Key} is needed when {key} is {value}.";
    }

    private static (string Key, string Value) ParseCondition(string condition)
    {
        var separator = condition.IndexOf('=');

        return (condition[..separator], condition[(separator + 1)..]);
    }

    /// <summary>The action's properties read the way the backend reads them: by declared key, falling back to its legacy aliases; the first value of a key wins.</summary>
    private sealed class ActionValues
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public ActionValues(ActionTypeSpec spec, IReadOnlyList<ActionPropertyModel> properties, bool ignoreValueCase)
        {
            Spec = spec;
            Properties = properties;
            IgnoreValueCase = ignoreValueCase;

            foreach (var property in properties.Where(p => !string.IsNullOrWhiteSpace(p?.PropertyName) && !string.IsNullOrWhiteSpace(p.PropertyValue)))
                _values.TryAdd(property.PropertyName, property.PropertyValue);
        }

        public ActionTypeSpec Spec { get; }

        public IReadOnlyList<ActionPropertyModel> Properties { get; }

        public bool IgnoreValueCase { get; }

        public PropertySpec Declared(string key) => ActionPropertiesValidator.Declared(Spec, key);

        public string ValueOf(string key) => KeysOf(Spec.Properties.FirstOrDefault(p => p.Key == key)).Select(k => _values.GetValueOrDefault(k)).FirstOrDefault(v => v != null);

        public bool IsSet(PropertySpec property) => KeysOf(property).Any(_values.ContainsKey);

        private static IEnumerable<string> KeysOf(PropertySpec property) => property == null ? [] : (property.Aliases ?? []).Prepend(property.Key);
    }
}
