using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Message.Attributes;

namespace Squid.Core.Services.ResourceTypes;

/// <summary>
/// A message that creates or edits a resource of a catalog's kind, as the catalog checks it: the catalog its
/// <see cref="ResourceTypeDiscriminatorAttribute"/> property names, the type it names (null when it names none), whether it is an edit, its body as
/// JSON (the field names it is sent with) and the JSON names of its <see cref="ShapedByResourceTypeAttribute"/> objects. Read from the attributes
/// alone, so any message marked so is checked the same way.
/// </summary>
public sealed record ResourceTypeSubject(IResourceTypeCatalog Catalog, string Type, bool Edit, JsonObject Body, IReadOnlyList<string> ShapedLocations, Type DiscriminatorType)
{
    private static readonly JsonSerializerOptions BodyOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The subject of <paramref name="message"/>; null when no property of it names a resource type.</summary>
    public static ResourceTypeSubject Of(object message)
    {
        if (message == null || DiscriminatorOf(message.GetType()) is not { } discriminator) return null;

        var attribute = discriminator.GetCustomAttribute<ResourceTypeDiscriminatorAttribute>()!;
        var body = JsonSerializer.SerializeToNode(message, message.GetType(), BodyOptions) as JsonObject ?? new JsonObject();

        return new ResourceTypeSubject(ResourceTypeCatalogs.Find(attribute.Kind), TypeName(discriminator.PropertyType, discriminator.GetValue(message)), attribute.Edit, body, ShapedOf(message.GetType()).Select(JsonName).ToList(), discriminator.PropertyType);
    }

    /// <summary>The same edit read against <paramref name="stored"/> (the resource as stored, as JSON): what the resource already was.</summary>
    public ResourceTypeSubject AsStored(JsonObject stored) => this with { Body = stored, Type = TypeName(DiscriminatorType, stored[Catalog.Discriminator]) };

    /// <summary>The property of <paramref name="messageType"/> that names its resource type; null when none does.</summary>
    public static PropertyInfo DiscriminatorOf(Type messageType) => messageType?.GetProperties(BindingFlags.Public | BindingFlags.Instance).FirstOrDefault(p => p.IsDefined(typeof(ResourceTypeDiscriminatorAttribute), true));

    public static IEnumerable<PropertyInfo> ShapedOf(Type messageType) => messageType.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(IsShaped);

    public static bool IsShaped(PropertyInfo property) => property?.IsDefined(typeof(ShapedByResourceTypeAttribute), true) == true;

    public static string JsonName(PropertyInfo property) => JsonNamingPolicy.CamelCase.ConvertName(property.Name);

    /// <summary>
    /// The type name a discriminator value names: an enum's member name (its default naming no type), or the text itself (empty naming none).
    /// <paramref name="value"/> is the bound value, or a JSON value as a plan body carries it (a number or a name).
    /// </summary>
    public static string TypeName(Type discriminatorType, object value)
    {
        var enumType = Nullable.GetUnderlyingType(discriminatorType) ?? discriminatorType;

        if (!enumType.IsEnum) return value is JsonValue json ? (json.TryGetValue<string>(out var text) ? NullIfEmpty(text) : null) : NullIfEmpty(value as string);

        return EnumMember(enumType, value);
    }

    private static string EnumMember(Type enumType, object value)
    {
        var member = value switch
        {
            JsonValue json when json.TryGetValue<int>(out var number) => Enum.ToObject(enumType, number),
            JsonValue json when json.TryGetValue<string>(out var name) && Enum.TryParse(enumType, name, true, out var parsed) => parsed,
            Enum enumValue => enumValue,
            _ => null
        };

        return member == null || Convert.ToInt64(member) == 0 || !Enum.IsDefined(enumType, member) ? null : member.ToString();
    }

    private static string NullIfEmpty(string text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
