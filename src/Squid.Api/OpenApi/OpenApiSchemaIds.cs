namespace Squid.Api.OpenApi;

/// <summary>
/// Schema ids: a type's own name, and for a generic type its name followed by its arguments (<c>PagedResult&lt;TargetTagDto&gt;</c> →
/// <c>PagedResultOfTargetTagDto</c>, <c>Dictionary&lt;string, int&gt;</c> → <c>DictionaryOfStringAndInt32</c>), so an envelope and its payload
/// read in order. Two types the rule would give one id fail document generation, which the quality gate catches.
/// </summary>
public static class OpenApiSchemaIds
{
    public static string For(Type type)
    {
        if (type.IsArray) return $"ArrayOf{For(type.GetElementType())}";

        if (!type.IsGenericType) return type.Name;

        return $"{GenericName(type)}Of{string.Join("And", type.GetGenericArguments().Select(For))}";
    }

    private static string GenericName(Type type) => type.Name[..type.Name.IndexOf('`')];
}
