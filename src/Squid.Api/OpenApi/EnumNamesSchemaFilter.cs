using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// An enum the API sends as a number keeps its integer schema; <c>x-enum-varnames</c> names the member of each value, in the order of
/// <c>enum</c>, so a client can map names to values. An enum sent as its name already lists the names and is left alone.
/// </summary>
public sealed class EnumNamesSchemaFilter : ISchemaFilter
{
    public const string Extension = "x-enum-varnames";

    public void Apply(OpenApiSchema schema, SchemaFilterContext context)
    {
        if (!context.Type.IsEnum || schema.Type != "integer" || schema.Enum is not { Count: > 0 }) return;

        var names = new OpenApiArray();

        names.AddRange(schema.Enum.Select(v => (IOpenApiAny)new OpenApiString(NameOf(context.Type, v))));

        schema.Extensions[Extension] = names;
    }

    private static string NameOf(Type enumType, IOpenApiAny value) => Enum.GetName(enumType, Enum.ToObject(enumType, ValueOf(value))) ?? string.Empty;

    private static long ValueOf(IOpenApiAny value) => value switch
    {
        OpenApiInteger i => i.Value,
        OpenApiLong l => l.Value,
        _ => throw new InvalidOperationException($"Unexpected enum value {value.GetType().Name} in an integer enum schema")
    };
}
