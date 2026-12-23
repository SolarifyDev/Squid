using Squid.Message.Models.Deployments.Usage;

namespace Squid.Core.Services.Deployments.Usage;

/// <summary>The plain-language refusal for deleting an account or certificate that is still referred to.</summary>
public static class ResourceInUseMessage
{
    public static string Build(string resourceKind, IReadOnlyList<ResourceUsage> usages)
    {
        var lines = usages.GroupBy(u => u.ResourceId).Select(g => $"{resourceKind} {g.Key} is used by {string.Join(", ", g.Select(Describe))}");

        return $"Cannot delete: {string.Join("; ", lines)}. Remove or change those references first.";
    }

    private static string Describe(ResourceUsage usage) => usage.IsHidden ? "something you cannot see" : $"{usage.UsedByKind} '{usage.UsedByName}' (ID {usage.UsedById})";
}
