using System.Reflection;
using System.Text.Json;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Message.Attributes;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// Marks the secrets of a schema as its type declares them: <c>x-squid-secret: true</c> on a <see cref="SecretFieldAttribute"/> property, and
/// <c>x-squid-secret-when</c> naming the flag property of a <see cref="SecretWhenAttribute"/> one, and <c>x-squid-secret-when-key</c> naming the key
/// property of a <see cref="SecretWhenKeyAttribute"/> one (a step property's value, secret when the step type's spec marks its key Secret), so a
/// caller (an AI agent above all) can tell a value it must never echo or store. A secret property whose type is a schema of its own (a reference) is wrapped in a one-schema
/// <c>allOf</c>, the only form in which the mark survives beside a reference.
/// </summary>
public sealed class SecretFieldSchemaFilter : ISchemaFilter
{
    public const string Extension = "x-squid-secret";

    public const string WhenExtension = "x-squid-secret-when";

    public const string WhenKeyExtension = "x-squid-secret-when-key";

    public void Apply(OpenApiSchema schema, SchemaFilterContext context)
    {
        if (schema.Properties is not { Count: > 0 }) return;

        foreach (var property in context.Type.GetProperties(BindingFlags.Public | BindingFlags.Instance)) Mark(schema, property);
    }

    private static void Mark(OpenApiSchema schema, PropertyInfo property)
    {
        var secret = Attribute.IsDefined(property, typeof(SecretFieldAttribute), true);
        var when = Attribute.GetCustomAttribute(property, typeof(SecretWhenAttribute), true) as SecretWhenAttribute;
        var whenKey = Attribute.GetCustomAttribute(property, typeof(SecretWhenKeyAttribute), true) as SecretWhenKeyAttribute;

        if ((!secret && when == null && whenKey == null) || PropertyKey(schema, property.Name) is not { } key) return;

        var target = Markable(schema, key);

        if (secret) target.Extensions[Extension] = new OpenApiBoolean(true);

        if (when != null) target.Extensions[WhenExtension] = new OpenApiString(JsonNamingPolicy.CamelCase.ConvertName(when.FlagProperty));

        if (whenKey != null) target.Extensions[WhenKeyExtension] = new OpenApiString(JsonNamingPolicy.CamelCase.ConvertName(whenKey.KeyProperty));
    }

    // A reference is written as a bare $ref, which drops anything beside it: a secret object is wrapped in a one-schema allOf that carries the mark.
    private static OpenApiSchema Markable(OpenApiSchema schema, string key)
    {
        var property = schema.Properties[key];

        if (property.Reference == null) return property;

        return schema.Properties[key] = new OpenApiSchema { AllOf = [property] };
    }

    private static string PropertyKey(OpenApiSchema schema, string name) => schema.Properties.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
}
