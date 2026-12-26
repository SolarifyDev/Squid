using Squid.Message.Enums;

namespace Squid.Message.Models.Authorization;

/// <summary>The access setting of the projects a decision looks at. A project that is not listed follows space access.</summary>
public sealed record ProjectAccessLevels(IReadOnlyDictionary<int, ProjectAccess> ByProjectId)
{
    /// <summary>The project groups asked about that hold an open project. A member who sees the project sees its group, to navigate to it.</summary>
    public IReadOnlySet<int> GroupsWithAnOpenProject { get; init; } = new HashSet<int>();

    public static ProjectAccessLevels AllFollowSpace { get; } = new(new Dictionary<int, ProjectAccess>());

    public ProjectAccess Of(int? projectId) => projectId is { } id && ByProjectId.TryGetValue(id, out var access) ? access : ProjectAccess.FollowsSpace;
}
