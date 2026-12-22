namespace Squid.IntegrationTests.Services.Authorization.Frozen;

/// <summary>Every built-in role and a custom one, each held in every kind of scope, and the callers whose rights come about in another way.</summary>
public static class FrozenCallers
{
    public const string CustomRole = "Release Runner";
    public const string SpaceOwner = "Space Owner";

    /// <summary>What the custom role holds: rights of several built-in roles that none of them holds together.</summary>
    public static readonly string[] CustomPermissions = ["ProjectView", "ReleaseView", "ReleaseCreate", "DeploymentView", "DeploymentCreate", "EnvironmentView", "MachineView", "MachineEdit", "TeamView", "TaskView"];

    public static readonly string[] Roles = ["System Administrator", SpaceOwner, "Project Deployer", "Project Contributor", "Project Viewer", "Environment Manager", "System Service Account", "Agent Publisher", CustomRole];

    private static readonly (string Name, Func<string, FrozenGrant> On)[] Scopes =
    [
        ("the space", role => new FrozenGrant(role)),
        ("Shop", role => new FrozenGrant(role, Projects: [FrozenWorld.Shop])),
        ("group Front", role => new FrozenGrant(role, Groups: [FrozenWorld.Front])),
        ("Test", role => new FrozenGrant(role, Environments: [FrozenWorld.Test])),
        ("Shop in Test", role => new FrozenGrant(role, Projects: [FrozenWorld.Shop], Environments: [FrozenWorld.Test])),
        ("group Back in Production", role => new FrozenGrant(role, Groups: [FrozenWorld.Back], Environments: [FrozenWorld.Production])),
        ("Shop or group Back", role => new FrozenGrant(role, Projects: [FrozenWorld.Shop], Groups: [FrozenWorld.Back])),
        ("every space", role => new FrozenGrant(role, Space: null))
    ];

    public static readonly IReadOnlyList<FrozenCaller> All = [.. Roles.SelectMany(role => Scopes.Select(scope => new FrozenCaller($"{role} on {scope.Name}", scope.On(role)))), .. Special()];

    /// <summary>What a list shows depends on the scope a permission is held in, not on which role holds it: one role in every scope, and every special caller.</summary>
    public static readonly IReadOnlyList<FrozenCaller> Readers = [.. All.Where(caller => caller.Name.StartsWith($"{SpaceOwner} on ", StringComparison.Ordinal) || caller.Name == "Project Viewer on the space"), .. Special()];

    private static IEnumerable<FrozenCaller> Special()
    {
        yield return new FrozenCaller("Nobody: in no team");
        yield return new FrozenCaller("In a team without a role") { HasTeamWithoutRole = true };
        yield return new FrozenCaller("Disabled space owner", new FrozenGrant(SpaceOwner)) { IsDisabled = true };
        yield return new FrozenCaller("Service account publishing to Shop", new FrozenGrant("Agent Publisher", Projects: [FrozenWorld.Shop])) { IsService = true };
        yield return new FrozenCaller("Viewer through Everyone", new FrozenGrant("Project Viewer")) { ThroughEveryone = true };
        yield return new FrozenCaller("Owner of the other space", new FrozenGrant(SpaceOwner, Space: FrozenWorld.Other));
        yield return new FrozenCaller("Owner of both spaces", new FrozenGrant(SpaceOwner), new FrozenGrant(SpaceOwner, Space: FrozenWorld.Other));
        yield return new FrozenCaller("Viewer of Shop, owner of the other space", new FrozenGrant("Project Viewer", Projects: [FrozenWorld.Shop]), new FrozenGrant(SpaceOwner, Space: FrozenWorld.Other));
        yield return new FrozenCaller("Two teams: owner on Shop, owner in Production", new FrozenGrant(SpaceOwner, Projects: [FrozenWorld.Shop]), new FrozenGrant(SpaceOwner, Environments: [FrozenWorld.Production]));
        yield return new FrozenCaller("Two teams: views the space, deploys Shop to Test", new FrozenGrant("Project Viewer"), new FrozenGrant("Project Deployer", Projects: [FrozenWorld.Shop], Environments: [FrozenWorld.Test]));
        yield return new FrozenCaller("Everywhere on Shop", new FrozenGrant(SpaceOwner, Space: null, Projects: [FrozenWorld.Shop]));
        yield return new FrozenCaller("Through the space's owners team", new FrozenGrant(SpaceOwner)) { OwnersTeamOf = FrozenWorld.Main };
        yield return new FrozenCaller("Role on a project that is gone", new FrozenGrant(SpaceOwner, Projects: [FrozenWorld.Gone]));
        yield return new FrozenCaller("Squid itself") { IsInternal = true };
        yield return new FrozenCaller("Not signed in") { IsUnidentified = true };
    }
}
