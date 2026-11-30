using System.Linq;
using Squid.Core.Services.Authorization.Scopes;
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

        ResourceScopeRules.Allows(grant, new ResourceScopeTarget(projectId, projectGroupId, environmentId)).ShouldBe(expected);
    }

    private static HashSet<int> Ids(string list) => list == "-" ? [] : list.Split(',').Select(int.Parse).ToHashSet();
}
