using System.Collections;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Squid.Message.Models.Deployments.ActionTypes;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>
/// Terse builders for <see cref="PropertySchema"/>, so a hand-declared schema reads like the payload it describes, and <see cref="FromModel"/>,
/// which derives a schema from the C# model a handler deserializes the value into: the model stays the single source of its shape.
/// </summary>
internal static class PropertySchemas
{
    internal const string Object = "object";
    internal const string Array = "array";
    internal const string String = "string";
    internal const string Integer = "integer";
    internal const string Number = "number";
    internal const string Boolean = "boolean";

    internal static PropertySchema Str(string description = null) => new() { Type = String, Description = description };

    internal static PropertySchema Int(string description = null) => new() { Type = Integer, Description = description };

    internal static PropertySchema OneOf(string description, params object[] values) => new() { Type = String, Description = description, Enum = values };

    /// <summary>A string or a whole number: the reader takes either (<c>GetStringOrNumber</c>).</summary>
    internal static PropertySchema StrOrInt(string description = null) => new() { Description = description, AnyOf = [Str(), Int()] };

    internal static PropertySchema Obj(params (string Name, PropertySchema Schema)[] properties) => new() { Type = Object, Properties = properties.ToDictionary(p => p.Name, p => p.Schema) };

    /// <summary>An object whose keys are free and whose every value matches <paramref name="values"/>.</summary>
    internal static PropertySchema MapOf(PropertySchema values, string description = null) => new() { Type = Object, Description = description, Values = values };

    internal static PropertySchema ArrayOf(PropertySchema items, string description = null) => new() { Type = Array, Description = description, Items = items };

    internal static PropertySchema AnyObject(string description) => new() { Type = Object, Description = description };

    internal static PropertySchema Any(string description, params PropertySchema[] alternatives) => new() { Description = description, AnyOf = alternatives };

    internal static PropertySchema Describe(this PropertySchema schema, string description) => schema with { Description = description };

    internal static PropertySchema Require(this PropertySchema schema, params string[] keys) => schema with { Required = keys };

    internal static PropertySchema IgnoringCase(this PropertySchema schema) => schema with { CaseInsensitive = true };

    internal static PropertySchema Opened(this PropertySchema schema) => schema with { Open = true };

    /// <summary>Names a shape used in more than one place, so a described schema writes it once under <c>$defs</c>.</summary>
    internal static PropertySchema Named(this PropertySchema schema, string definition) => schema with { Definition = definition };

    internal static PropertySchema NonEmpty(this PropertySchema schema) => schema with { MinLength = 1 };

    /// <summary>Attaches <paramref name="schema"/> to a Json or Yaml property.</summary>
    internal static PropertySpec WithSchema(this PropertySpec spec, PropertySchema schema) => spec with { JsonSchema = schema };

    // ── From a model ────────────────────────────────────────────────────────

    /// <summary>
    /// The schema of <paramref name="model"/> as <paramref name="options"/> deserializes it: each public readable property under its JSON name
    /// (<see cref="JsonPropertyNameAttribute"/>, else the naming policy), keys matched without case when the options say so, an
    /// <see cref="AllowedValuesAttribute"/> as an enum and a <see cref="DescriptionAttribute"/> as the description.
    /// </summary>
    internal static PropertySchema FromModel(Type model, JsonSerializerOptions options) => ForType(model, options);

    private static PropertySchema ForType(Type type, JsonSerializerOptions options)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        if (underlying == typeof(string)) return Str();

        if (underlying == typeof(bool)) return new PropertySchema { Type = Boolean };

        if (underlying == typeof(int) || underlying == typeof(long)) return Int();

        if (underlying == typeof(double) || underlying == typeof(decimal)) return new PropertySchema { Type = Number };

        if (MapValueType(underlying) is { } valueType) return MapOf(ForType(valueType, options));

        if (ElementType(underlying) is { } elementType) return ArrayOf(ForType(elementType, options));

        return ObjectOf(underlying, options);
    }

    private static PropertySchema ObjectOf(Type type, JsonSerializerOptions options)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && p.GetCustomAttribute<JsonIgnoreAttribute>() == null);

        return Obj(properties.Select(p => (JsonName(p, options), PropertyOf(p, options))).ToArray()) with { CaseInsensitive = options.PropertyNameCaseInsensitive };
    }

    private static PropertySchema PropertyOf(PropertyInfo property, JsonSerializerOptions options)
    {
        var schema = ForType(property.PropertyType, options) with { Description = property.GetCustomAttribute<DescriptionAttribute>()?.Description };

        if (property.GetCustomAttribute<AllowedValuesAttribute>() is { } allowed) schema = schema with { Enum = allowed.Values.Select(v => (object)v?.ToString()).ToList(), CaseInsensitive = true };

        return schema;
    }

    private static string JsonName(PropertyInfo property, JsonSerializerOptions options) => property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? options.PropertyNamingPolicy?.ConvertName(property.Name) ?? property.Name;

    private static Type MapValueType(Type type) => DictionaryInterface(type)?.GetGenericArguments()[1];

    private static Type DictionaryInterface(Type type) => new[] { type }.Concat(type.GetInterfaces()).FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>) && i.GetGenericArguments()[0] == typeof(string));

    private static Type ElementType(Type type) => type.IsArray ? type.GetElementType() : typeof(IEnumerable).IsAssignableFrom(type) ? new[] { type }.Concat(type.GetInterfaces()).FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0] : null;
}
