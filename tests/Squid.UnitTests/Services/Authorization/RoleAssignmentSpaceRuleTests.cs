using System.Collections.Generic;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.UnitTests.Services.Authorization;

public class RoleAssignmentSpaceRuleTests
{
    [Theory]
    [InlineData(1, 1, true)]       // space team, own space
    [InlineData(1, 2, false)]      // space team, another space
    [InlineData(1, null, false)]   // space team, system level
    [InlineData(0, 2, true)]       // system team, any space
    [InlineData(0, null, true)]    // system team, system level
    public void Allows(int teamSpaceId, int? assignmentSpaceId, bool expected)
    {
        RoleAssignmentSpaceRule.Allows(teamSpaceId, assignmentSpaceId).ShouldBe(expected);
    }

    [Fact]
    public void Refusal_InAnotherSpace_NamesBothSpaces()
    {
        var refusal = RoleAssignmentSpaceRule.Refusal(5, 1, 2).ShouldBeOfType<RoleAssignmentInAnotherSpaceException>();

        refusal.Message.ShouldBe("Team 5 belongs to space 1; its roles can only be assigned in space 1, not in space 2");
        (refusal.TeamId, refusal.TeamSpaceId, refusal.SpaceId).ShouldBe((5, 1, 2));
    }

    [Fact]
    public void Refusal_AtSystemLevel_NamesTheTeamSpace()
    {
        var refusal = RoleAssignmentSpaceRule.Refusal(5, 1, null).ShouldBeOfType<SystemRoleAssignmentToSpaceTeamException>();

        refusal.Message.ShouldBe("Team 5 belongs to space 1; its roles can only be assigned in space 1, not at system level");
        (refusal.TeamId, refusal.TeamSpaceId).ShouldBe((5, 1));
    }

    [Fact]
    public void ForeignIds_AreTheResourcesOfAnotherSpace_InIdOrder()
    {
        var located = new List<LocatedResource> { Located(9, 2), Located(3, 1), Located(4, null), Located(8, 3) };

        RoleAssignmentSpaceRule.ForeignIds(located, 1).ShouldBe([8, 9]);
    }

    [Fact]
    public void ForeignIds_NoneFound_IsEmpty()
    {
        RoleAssignmentSpaceRule.ForeignIds([], 1).ShouldBeEmpty();
    }

    private static LocatedResource Located(int id, int? spaceId) => new(ResourceKind.Project, id, spaceId, []);
}
