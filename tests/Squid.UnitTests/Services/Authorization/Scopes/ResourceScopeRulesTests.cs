using System.Linq;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.UnitTests.Services.Authorization.Scopes;

/// <summary>
/// Decision table for one role's scope against one target. Fixture: project 1 and project 2 sit in group 10; project 3 sits in group 20.
/// Role columns: projects / groups / environments it is restricted to ("-" = unrestricted). Target columns: project / group / environment.
/// </summary>
public class ResourceScopeRulesTests
{
    [Theory]
    // Unrestricted role: everything, including space-level (empty) targets.
    [InlineData("-", "-", "-", 1, 10, 100, true)]
    [InlineData("-", "-", "-", null, null, null, true)]
    // Project-scoped role.
    [InlineData("1", "-", "-", 1, 10, null, true)]
    [InlineData("1", "-", "-", 2, 10, null, false)]
    [InlineData("1", "-", "-", 1, null, null, true)]
    [InlineData("1", "-", "-", null, null, 100, true)]
    [InlineData("1", "-", "-", null, 10, null, false)]
    // Project-group-scoped role covers the group's projects, and the group itself.
    [InlineData("-", "10", "-", 2, 10, null, true)]
    [InlineData("-", "10", "-", 3, 20, null, false)]
    [InlineData("-", "10", "-", null, 10, null, true)]
    [InlineData("-", "10", "-", null, 20, null, false)]
    [InlineData("-", "10", "-", 2, null, null, false)]
    // Projects and groups together are one dimension: listed project OR project of a listed group.
    [InlineData("3", "10", "-", 3, 20, null, true)]
    [InlineData("3", "10", "-", 1, 10, null, true)]
    [InlineData("3", "10", "-", 4, 30, null, false)]
    // Environment-scoped role.
    [InlineData("-", "-", "100", 1, 10, 100, true)]
    [InlineData("-", "-", "100", 1, 10, 200, false)]
    [InlineData("-", "-", "100", 1, 10, null, true)]
    // Combined: both dimensions must hold.
    [InlineData("1", "-", "100", 1, 10, 100, true)]
    [InlineData("1", "-", "100", 1, 10, 200, false)]
    [InlineData("1", "-", "100", 2, 10, 100, false)]
    [InlineData("-", "10", "100", 2, 10, 100, true)]
    [InlineData("-", "10", "100", 3, 20, 100, false)]
    public void Allows(string projects, string groups, string environments, int? projectId, int? projectGroupId, int? environmentId, bool expected)
    {
        var grant = new RoleScopeGrant(Ids(projects), Ids(groups), Ids(environments));

        ResourceScopeRules.Allows(grant, new ResourceScopeTarget(projectId, projectGroupId, environmentId), ProjectAccessLevels.AllFollowSpace).ShouldBe(expected);
    }

    // Project 1 is private, project 2 is open to the space, both in group 10; project 3 in group 20 follows the space.
    [Theory]
    [InlineData("-", "-", "-", false, 1, 10, null, false)]     // the whole space
    [InlineData("-", "10", "-", false, 1, 10, null, false)]    // its group
    [InlineData("-", "-", "100", false, 1, 10, 100, false)]    // its environment
    [InlineData("1", "-", "-", false, 1, 10, null, true)]      // the project itself
    [InlineData("1", "-", "100", false, 1, 10, 200, false)]    // the project itself, another environment
    [InlineData("1", "-", "100", false, 1, 10, 100, true)]
    [InlineData("-", "-", "-", true, 1, 10, null, true)]       // a space owner
    [InlineData("-", "-", "-", false, 2, 10, null, true)]      // open: nothing is taken away
    [InlineData("3", "-", "-", false, 2, 10, null, false)]     // open widens what members see, not what a role reaches
    [InlineData("-", "-", "-", false, 3, 20, null, true)]
    public void PrivateProject_IsReachedOnlyByRolesOnIt_AndSpaceOwners(string projects, string groups, string environments, bool coversPrivate, int projectId, int projectGroupId, int? environmentId, bool expected)
    {
        var grant = new RoleScopeGrant(Ids(projects), Ids(groups), Ids(environments)) { CoversPrivateProjects = coversPrivate };

        ResourceScopeRules.Allows(grant, new ResourceScopeTarget(projectId, projectGroupId, environmentId), OneOfEach).ShouldBe(expected);
    }

    [Theory]
    [InlineData(2, 10, true)]
    [InlineData(1, 10, false)]
    [InlineData(3, 20, false)]
    [InlineData(null, 10, false)]
    [InlineData(null, null, false)]
    public void OpenProjects_CoverOnlyTheOpenProject(int? projectId, int? projectGroupId, bool expected)
    {
        ResourceScopeRules.Allows(RoleScopeGrant.OpenProjects, new ResourceScopeTarget(projectId, projectGroupId), OneOfEach).ShouldBe(expected);
    }

    [Theory]
    [InlineData(false, true)]    // how grants have always been stored: no list, every project
    [InlineData(true, false)]
    public void EmptyProjectList_MeansNone_ForAGrantLimitedToProjects(bool limited, bool expected)
    {
        var grant = new RoleScopeGrant(Ids("-"), Ids("-"), Ids("-")) { LimitedToProjects = limited };

        ResourceScopeRules.Allows(grant, new ResourceScopeTarget(3, 20), OneOfEach).ShouldBe(expected);
        ResourceScopeRules.IsUnrestricted(grant with { CoversPrivateProjects = true }).ShouldBe(expected);
    }

    // Told apart so a private project cannot be discovered: one hidden only by its privacy looks missing, one out of the role's scope anyway is refused as always.
    [Theory]
    [InlineData("-", typeof(PrivateProjectException))]
    [InlineData("3", typeof(PermissionDeniedException))]
    public void Refusal_OfAPrivateProject_LooksLikeAMissingOne(string projects, Type expected)
    {
        var grants = new PermissionGrants(Permission.ProjectView, [new RoleScopeGrant(Ids(projects), Ids("-"), Ids("-"))]);

        var ex = Record.Exception(() => ResourceScopeRules.EnsureCovered([grants], [new ResourceScopeTarget(1, 10)], OneOfEach, _ => "refused"));

        ex.ShouldBeOfType(expected);
    }

    private static readonly ProjectAccessLevels OneOfEach = new(new Dictionary<int, ProjectAccess> { [1] = ProjectAccess.Private, [2] = ProjectAccess.Open });

    private static HashSet<int> Ids(string list) => list == "-" ? [] : list.Split(',').Select(int.Parse).ToHashSet();
}
