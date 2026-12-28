namespace Squid.IntegrationTests.Services.Authorization.Independent;

/// <summary>
/// Who may do what, written a second time from the words that describe it and not from the code that enforces it. Nothing here may use a
/// type of Squid.Core.
/// <list type="number">
/// <item>A person may do something to a thing when one role given to them allows it by itself. Two roles are never added together.</item>
/// <item>A role allows it when it holds the permission, holds it in the thing's space or everywhere, and none of its limits leaves the thing out.</item>
/// <item>A limit to projects or groups leaves out a thing of another project, and a group that is not listed. A thing of no project is not left out.</item>
/// <item>A limit to environments leaves out a thing of another environment. A thing of no environment is not left out.</item>
/// <item>A thing in several environments needs a role for each of them.</item>
/// <item>Somebody who administers the system everywhere may do everything.</item>
/// </list>
/// </summary>
public static class PlainRule
{
    public static bool May(Person person, string permission, Thing thing)
    {
        if (AdministersTheSystem(person)) return true;
        if (!HoldsInSpace(person, permission, thing.Space)) return false;
        if (thing.Environments.Length == 0) return person.Grants.Any(grant => Allows(grant, permission, thing, null));

        return thing.Environments.All(environment => person.Grants.Any(grant => Allows(grant, permission, thing, environment)));
    }

    /// <summary>Asking for a list at all: the permission somewhere in the space.</summary>
    public static bool HoldsInSpace(Person person, string permission, int space) => AdministersTheSystem(person) || person.Grants.Any(grant => grant.Permissions.Contains(permission) && IsIn(grant, space));

    /// <summary>A list shows what the person may open, and also the group of a project they were given, so that they can find the project.</summary>
    public static bool Lists(Person person, string permission, Thing thing, World world)
    {
        if (May(person, permission, thing)) return true;

        return thing.Kind == Kind.ProjectGroup && person.Grants.Any(grant => grant.Permissions.Contains(permission) && IsIn(grant, thing.Space) && grant.Projects.Any(id => world.Things.Any(other => other.Kind == Kind.Project && other.Id == id && other.Group == thing.Id)));
    }

    private static bool AdministersTheSystem(Person person) => person.Grants.Any(grant => grant.Space == null && grant.Permissions.Contains("AdministerSystem"));

    private static bool Allows(Grant grant, string permission, Thing thing, int? environment)
    {
        if (!grant.Permissions.Contains(permission) || !IsIn(grant, thing.Space)) return false;

        var limitedToProjects = grant.Projects.Length + grant.Groups.Length > 0;

        if (limitedToProjects && thing.Project is { } project && !grant.Projects.Contains(project) && !grant.Groups.Contains(thing.Group ?? 0)) return false;
        if (limitedToProjects && thing.Project == null && thing.Group is { } group && !grant.Groups.Contains(group)) return false;

        return grant.Environments.Length == 0 || environment == null || grant.Environments.Contains(environment.Value);
    }

    private static bool IsIn(Grant grant, int space) => grant.Space == null || grant.Space == space;
}
