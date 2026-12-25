using System.Text.Json.Nodes;
using Squid.Message.Attributes;
using Squid.Message.Models.ResourceTypes;

namespace Squid.Core.Services.ResourceTypes;

/// <summary>
/// Which members of a <see cref="ShapedByResourceTypeAttribute"/> object are secret in a plan: a field the catalog marks secret for the type the
/// object's message names, and nothing else. It fails closed: while the type is not named, not in the catalog, or the member is not one of its
/// fields, every member of a <see cref="SecretFieldAttribute"/> object is secret (and of a plain object, none is).
/// </summary>
public static class ResourceTypeSecrets
{
    /// <summary>
    /// Whether member <paramref name="member"/> of the shaped object <paramref name="shaped"/> is secret, on <paramref name="owner"/> (the message
    /// body, read as JSON) of <paramref name="ownerType"/>.
    /// </summary>
    public static bool IsSecretMember(Type ownerType, JsonObject owner, PropertyInfo shaped, string member)
    {
        var whole = shaped.IsDefined(typeof(SecretFieldAttribute), true);

        if (TypeOf(ownerType, owner) is not { } type) return whole;

        return ResourceTypeCatalogs.FindField(type, ResourceTypeSubject.JsonName(shaped), member)?.Secret ?? whole;
    }

    private static ResourceTypeDto TypeOf(Type ownerType, JsonObject owner)
    {
        if (ResourceTypeSubject.DiscriminatorOf(ownerType) is not { } discriminator) return null;

        var catalog = ResourceTypeCatalogs.Find(discriminator.GetCustomAttribute<ResourceTypeDiscriminatorAttribute>()!.Kind);
        var value = owner.FirstOrDefault(p => string.Equals(p.Key, ResourceTypeSubject.JsonName(discriminator), StringComparison.OrdinalIgnoreCase)).Value;

        return ResourceTypeCatalogs.FindType(catalog, ResourceTypeSubject.TypeName(discriminator.PropertyType, value));
    }
}
