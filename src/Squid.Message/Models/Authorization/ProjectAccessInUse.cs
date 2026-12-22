namespace Squid.Message.Models.Authorization;

/// <summary>Whether any project was made private, and which spaces hold a project open to all their members. While neither is so, project access decides nothing.</summary>
public sealed record ProjectAccessInUse(bool HasPrivateProjects, IReadOnlySet<int> SpacesWithOpenProjects)
{
    public static ProjectAccessInUse None { get; } = new(false, new HashSet<int>());
}
