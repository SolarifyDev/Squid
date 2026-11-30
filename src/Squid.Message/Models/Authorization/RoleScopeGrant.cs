namespace Squid.Message.Models.Authorization;

/// <summary>
/// The scope one granting role carries: the projects, project groups and environments it is restricted to. An empty set leaves that
/// dimension unrestricted; projects and project groups together form one dimension (a project is covered when listed or when its group is).
/// </summary>
public sealed record RoleScopeGrant(IReadOnlySet<int> ProjectIds, IReadOnlySet<int> ProjectGroupIds, IReadOnlySet<int> EnvironmentIds)
{
    public static RoleScopeGrant Unrestricted { get; } = new(new HashSet<int>(), new HashSet<int>(), new HashSet<int>());
}
