namespace Squid.Message.Models.Authorization;

/// <summary>
/// The scope one granting role carries: the projects, project groups and environments it is restricted to. An empty set leaves that
/// dimension unrestricted; projects and project groups together form one dimension (a project is covered when listed or when its group is).
/// </summary>
public sealed record RoleScopeGrant(IReadOnlySet<int> ProjectIds, IReadOnlySet<int> ProjectGroupIds, IReadOnlySet<int> EnvironmentIds)
{
    /// <summary>Given on chosen projects: when none of them is left it covers no project, instead of every project.</summary>
    public bool LimitedToProjects { get; init; }

    /// <summary>Also covers private projects it does not list. A space owner's role does, and every role in a space without a private project.</summary>
    public bool CoversPrivateProjects { get; init; }

    /// <summary>The built-in Space Owner role on the whole space, or a system administrator: reaches every private project, now and later.</summary>
    public bool OwnsSpace { get; init; }

    /// <summary>Not a role: what every member of a space gets on its open projects, and on nothing else.</summary>
    public bool OpenProjectsOnly { get; init; }

    public static RoleScopeGrant Unrestricted { get; } = new(new HashSet<int>(), new HashSet<int>(), new HashSet<int>()) { CoversPrivateProjects = true, OwnsSpace = true };

    /// <summary>The scope of a role that is limited to nothing.</summary>
    public static RoleScopeGrant Everything { get; } = new(new HashSet<int>(), new HashSet<int>(), new HashSet<int>());

    public static RoleScopeGrant OpenProjects { get; } = new(new HashSet<int>(), new HashSet<int>(), new HashSet<int>()) { OpenProjectsOnly = true };
}
