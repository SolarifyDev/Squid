using System.Linq;
using System.Text.Json;
using Mediator.Net;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.IntegrationTests.Helpers;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>Whom a project can be shared with: who may ask, and that nothing is told about accounts outside its space but to somebody who knows a whole user name.</summary>
public class ProjectAccessCandidatesTests : FrozenWorldTestBase<ProjectAccessCandidatesTests>
{
    private const int Ann = 2851, Annette = 2852, HannahOutside = 2853, DisabledMember = 2854, SystemMember = 2855, Robot = 2856, GuestAnn = 2857, MailAsName = 2858, InPerson = 2859, DisabledOutside = 2860, SystemOutside = 2861, ThroughSystemTeam = 2862, Signs = 2863;
    private const int Annapolis = 2871, AnnaOther = 2872, AnnaSystem = 2873;

    private static readonly FrozenCaller Owner = Named("Space Owner on the space");

    public ProjectAccessCandidatesTests() : base("ProjectAccessCandidates", "squid_it_project_access_candidates")
    {
    }

    [Theory]
    [InlineData(ProjectAccess.FollowsSpace)]
    [InlineData(ProjectAccess.Private)]
    [InlineData(ProjectAccess.Open)]
    public async Task OnlyWhoeverDecidesAboutAccessInEveryEnvironment_MayAsk(ProjectAccess access)
    {
        await SeedPeopleAsync();
        if (access != ProjectAccess.FollowsSpace) await RunSqlAsync(FrozenWorld.AccessSql(FrozenWorld.Shop, access));
        var (allowed, decidesInPart) = (0, 0);

        foreach (var caller in FrozenCallers.All.Where(caller => !caller.IsUnidentified && !caller.IsInternal))
        {
            var held = await DecidesAsync(caller);

            (await TryAskAsync(caller, "ann") != null).ShouldBe(held?.AllEnvironments == true, caller.Name);

            if (held?.AllEnvironments == true) allowed++;
            if (held is { AllEnvironments: false }) decidesInPart++;
        }

        allowed.ShouldBeGreaterThan(3, "otherwise nothing was compared");
        if (access == ProjectAccess.FollowsSpace) decidesInPart.ShouldBeGreaterThan(0, "somebody has to be limited to an environment");
    }

    [Theory]
    [InlineData("ann", new[] { Ann, Annette, InPerson }, new[] { Annapolis })]
    [InlineData("  ANN ", new[] { Ann, Annette, InPerson }, new[] { Annapolis })]
    [InlineData("nnett", new[] { Annette }, new int[0])]
    [InlineData("mia.wo", new[] { MailAsName }, new int[0])]
    [InlineData("%", new[] { Signs }, new int[0])]
    [InlineData("_", new[] { Signs }, new int[0])]
    [InlineData("\\", new[] { Signs }, new int[0])]
    [InlineData("@", new[] { Signs }, new int[0])]
    [InlineData("home", new[] { Signs }, new int[0])]
    [InlineData("build", new[] { Robot }, new int[0])]
    [InlineData("system", new[] { ThroughSystemTeam }, new int[0])]
    public async Task PartOfAName_FindsPeopleAndTeamsOfTheSpace(string keyword, int[] userIds, int[] teamIds)
    {
        await SeedPeopleAsync();

        var found = await AskAsync(keyword);

        found.Items.Where(c => c.UserId != null).Select(c => c.UserId.Value).ShouldBe(userIds, ignoreOrder: true);
        found.Items.Where(c => c.TeamId != null).Select(c => c.TeamId.Value).ShouldBe(teamIds, ignoreOrder: true);
        found.Items.ShouldAllBe(c => c.InSpace && c.UserId == null != (c.TeamId == null) && c.IsService == (c.UserId == Robot));
        found.TotalCount.ShouldBe(found.Items.Count);
    }

    [Theory]
    [InlineData("hannah.berg@example.com", HannahOutside, false)]
    [InlineData(" HANNAH.berg@EXAMPLE.com ", HannahOutside, false)]
    [InlineData("guest.ann", GuestAnn, false)]
    [InlineData("a.first@example.com", Ann, true)]
    [InlineData("mia.wong@example.com", MailAsName, true)]
    public async Task AWholeUserName_FindsWhoeverHasIt(string userName, int userId, bool inSpace)
    {
        await SeedPeopleAsync();

        var found = await AskAsync(userName);

        found.TotalCount.ShouldBe(1);
        found.Items.Single().ShouldSatisfyAllConditions(c => c.UserId.ShouldBe(userId), c => c.InSpace.ShouldBe(inSpace), c => c.Name.ShouldNotContain("@"));
    }

    // Also what is typed on the way to a whole user name, and beyond it.
    [Theory]
    [InlineData("nobody.at.all@example.com")]
    [InlineData("hannah.berg@example.co")]
    [InlineData("annah.berg@example.com")]
    [InlineData("hannah.berg@example.com.")]
    [InlineData("hannah.berg%")]
    [InlineData("Hannah")]
    [InlineData("Hannah Berg")]
    [InlineData("a.first")]
    [InlineData("example.com")]
    [InlineData("mia.wong@")]
    [InlineData("disabled.member")]
    [InlineData("Dora Member")]
    [InlineData("disabled.outside")]
    [InlineData("system.member")]
    [InlineData("Sys Member")]
    [InlineData("system.outside")]
    [InlineData("Anna of the other space")]
    [InlineData("Anna of no space")]
    public async Task WhateverElse_GetsTheSameAnswer(string keyword)
    {
        await SeedPeopleAsync();

        JsonSerializer.Serialize(await AskAsync(keyword)).ShouldBe("""{"Items":[],"TotalCount":0}""");
    }

    [Fact]
    public async Task AnAnswer_HoldsNamesOnly()
    {
        await SeedPeopleAsync();

        JsonSerializer.Serialize((await AskAsync("hannah.berg@example.com")).Items).ShouldBe("""[{"UserId":2853,"TeamId":null,"Name":"Hannah Berg","IsService":false,"InSpace":false}]""");
        (await AskAsync("mia")).Items.Single().Name.ShouldBe("mia.wong");
    }

    [Fact]
    public async Task WhoeverHasTheUserName_ComesFirst_ThenPagesByName()
    {
        await SeedPeopleAsync();
        await RunSqlAsync($"UPDATE user_account SET user_name = 'ann', normalized_user_name = 'ANN' WHERE id = {HannahOutside};");

        var all = await AskAsync("ann");

        all.Items.Select(c => c.UserId ?? c.TeamId).ShouldBe([HannahOutside, .. all.Items.Skip(1).OrderBy(c => c.Name, StringComparer.InvariantCulture).Select(c => c.UserId ?? c.TeamId)]);
        all.TotalCount.ShouldBe(5);

        var page = await AskAsync("ann", 1, 2);
        (page.TotalCount, string.Join(" ", page.Items.Select(c => c.Name))).ShouldBe((5, string.Join(" ", all.Items.Skip(1).Take(2).Select(c => c.Name))));
    }

    [Fact]
    public async Task Everybody_IsListedWithoutAKeyword_AndCanBeGivenARole()
    {
        await SeedPeopleAsync();

        var everybody = (await AskAsync(null)).Items;

        everybody.Select(c => c.UserId).ShouldContain(FrozenWorld.UserIdOf(Owner));
        everybody.ShouldAllBe(c => c.InSpace);
        everybody.ShouldNotContain(c => c.UserId == HannahOutside || c.UserId == GuestAnn || c.UserId == DisabledMember || c.UserId == SystemMember || c.TeamId == AnnaOther || c.TeamId == AnnaSystem);

        var viewer = await Run<IUserRoleDataProvider, int>(async provider => (await provider.GetAllAsync()).Single(role => role.Name == "Project Viewer").Id);

        foreach (var some in everybody.Chunk(100))
        {
            var command = new AddProjectRolesCommand { SpaceId = FrozenWorld.Main, ProjectId = FrozenWorld.Site, UserIds = some.Where(c => c.UserId != null).Select(c => c.UserId.Value).ToList(), TeamIds = some.Where(c => c.TeamId != null).Select(c => c.TeamId.Value).ToList(), UserRoleId = viewer, AllEnvironments = true };

            await using var scope = ScopeOf(Owner);
            (await scope.Resolve<IMediator>().SendAsync<AddProjectRolesCommand, AddProjectRolesResponse>(command)).Data.Roles.Count.ShouldBe(some.Length);
        }
    }

    [Fact]
    public async Task HowMuchIsRead_DoesNotGrowWithTheAccounts()
    {
        await SeedPeopleAsync();
        var (few, many) = (new SqlCapture(), new SqlCapture());

        await AskAsync("ann");
        var before = await AskAsync("ann", queries: few);
        await RunSqlAsync("""
            INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, is_service, created_date, last_modified_date) SELECT id, 'more' || id, 'MORE' || id, 'Ann ' || id, '-', false, false, false, now(), now() FROM generate_series(500001, 502000) id;
            INSERT INTO team_member (team_id, user_id) SELECT 2871, id FROM generate_series(500001, 501000) id;
            """);
        var after = await AskAsync("ann", queries: many);

        after.TotalCount.ShouldBe(before.TotalCount + 1000);
        after.Items.Count.ShouldBe(ListProjectAccessCandidatesRequest.MaxTake);
        few.Commands.Count.ShouldBeGreaterThan(2);
        many.Commands.ShouldBe(few.Commands);
    }

    private async Task SeedPeopleAsync()
    {
        await SeedAsync();
        await RunSqlAsync($"""
            INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, is_service, created_date, last_modified_date)
              SELECT id, user_name, upper(user_name), display_name, '-', disabled, system, service, now(), now() FROM (VALUES
              ({Ann}, 'a.first@example.com', 'Ann', false, false, false), ({Annette}, 'nettie', 'Annette', false, false, false), ({HannahOutside}, 'Hannah.Berg@example.com', 'Hannah Berg', false, false, false),
              ({DisabledMember}, 'disabled.member', 'Dora Member', true, false, false), ({SystemMember}, 'system.member', 'Sys Member', false, true, false), ({Robot}, 'robot', 'Build robot', false, false, true),
              ({GuestAnn}, 'guest.ann', 'Guest', false, false, false), ({MailAsName}, 'mia.wong@example.com', 'mia.wong@example.com', false, false, false), ({InPerson}, 'in.person', 'Joann', false, false, false),
              ({DisabledOutside}, 'disabled.outside', 'Dan Outside', true, false, false), ({SystemOutside}, 'system.outside', 'Sys Outside', false, true, false), ({ThroughSystemTeam}, 'through', 'Through a system team', false, false, false),
              ({Signs}, 'signs', '100%_\ @ home', false, false, false)) v (id, user_name, display_name, disabled, system, service);
            INSERT INTO team (id, name, space_id) VALUES ({Annapolis}, 'Annapolis office', {FrozenWorld.Main}), ({AnnaOther}, 'Anna of the other space', {FrozenWorld.Other}), ({AnnaSystem}, 'Anna of no space', 0);
            INSERT INTO team_member (team_id, user_id) SELECT {Annapolis}, unnest(ARRAY[{Ann}, {Annette}, {DisabledMember}, {SystemMember}, {Robot}, {MailAsName}, {Signs}]);
            INSERT INTO team_member (team_id, user_id) VALUES ({AnnaOther}, {HannahOutside}), ({AnnaSystem}, {ThroughSystemTeam});
            INSERT INTO scoped_user_role (id, user_id, user_role_id, space_id, limited_to_projects) SELECT 2981, {InPerson}, id, 1, false FROM user_role WHERE name = 'Project Viewer' UNION SELECT 2982, {GuestAnn}, id, 1, true FROM user_role WHERE name = 'Project Viewer';
            INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) SELECT 2983, {AnnaSystem}, id, 1 FROM user_role WHERE name = 'Project Viewer';
            INSERT INTO scoped_user_role_project (scoped_user_role_id, project_id) VALUES (2982, {FrozenWorld.Shop});
            """);
    }

    private async Task<MyProjectPermissionDto> DecidesAsync(FrozenCaller caller)
    {
        await using var scope = ScopeOf(caller);

        try
        {
            return (await scope.Resolve<IMyProjectPermissionsService>().GetAsync(FrozenWorld.Shop, default)).Permissions.SingleOrDefault(p => p.Permission == nameof(Permission.ProjectAccessEdit));
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            return null;
        }
    }

    private async Task<PagedResult<ProjectAccessCandidateDto>> TryAskAsync(FrozenCaller caller, string keyword)
    {
        try
        {
            return await AskAsync(keyword, caller: caller);
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            return null;
        }
    }

    private async Task<PagedResult<ProjectAccessCandidateDto>> AskAsync(string keyword, int skip = 0, int take = ListProjectAccessCandidatesRequest.MaxTake, FrozenCaller caller = null, SqlCapture queries = null)
    {
        await using var asked = ScopeOf(caller ?? Owner);
        await using var scope = asked.BeginLifetimeScope(queries == null ? _ => { } : queries.Registration(ConnectionString));

        var request = new ListProjectAccessCandidatesRequest { SpaceId = FrozenWorld.Main, ProjectId = FrozenWorld.Shop, Keyword = keyword, Skip = skip, Take = take };

        return (await scope.Resolve<IMediator>().RequestAsync<ListProjectAccessCandidatesRequest, ListProjectAccessCandidatesResponse>(request)).Data;
    }

    private static bool IsRefusal(Exception ex) => ex is PermissionDeniedException or PrivateProjectException or ResourceInUngrantedSpaceException;

    private static FrozenCaller Named(string name) => FrozenCallers.All.Single(caller => caller.Name == name);
}
