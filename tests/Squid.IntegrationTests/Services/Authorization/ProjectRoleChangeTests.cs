using System.Text.Json;
using Mediator.Net;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Teams.Exceptions;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Commands.Authorization;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Teams;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>Giving people and teams a role on one project, changing it and taking it away, through the real pipeline with the callers of <see cref="FrozenWorld"/>.</summary>
public class ProjectRoleChangeTests : FrozenWorldTestBase<ProjectRoleChangeTests>
{
    private const int OrdinaryTeam = 1801, TeamOfTheOtherSpace = 1802;

    private static readonly FrozenCaller Owner = Named("Space Owner on the space");
    private static readonly FrozenCaller Newcomer = Named("Nobody: in no team");
    private static readonly int NewcomerId = FrozenWorld.UserIdOf(Newcomer);

    public ProjectRoleChangeTests() : base("ProjectRoleChange", "squid_it_project_role_change")
    {
    }

    // The same people who may set who the project is open to, and nobody whose role is limited to some environments.
    [Fact]
    public async Task OnlyOwnersOfTheProject_InEveryEnvironment_MayGiveChangeAndTakeAway()
    {
        await SeedAsync();
        var standing = (await GiveAsync(Owner, Settings("Project Viewer"), users: [FrozenWorld.Colleague])).Single();
        string[] expected = ["System Administrator on every space", "Space Owner on the space", "Space Owner on Shop", "Space Owner on group Front", "Space Owner on Shop or group Back", "Space Owner on every space", "Owner of both spaces", "Two teams: owner on Shop, owner in Production", "Everywhere on Shop", "Through the space's owners team", "Squid itself"];

        var lists = new List<string>();
        var gives = new List<string>();
        var changes = new List<string>();
        var takes = new List<string>();

        foreach (var caller in FrozenCallers.All)
        {
            if (await IsAllowedAsync(() => ListAsync(caller))) lists.Add(caller.Name);

            if (await IsAllowedAsync(() => GiveAsync(caller, Settings("Project Viewer"), users: [NewcomerId])))
            {
                gives.Add(caller.Name);
                await RunSqlAsync($"DELETE FROM scoped_user_role WHERE user_id = {NewcomerId};");
            }

            if (await IsAllowedAsync(() => ChangeAsync(caller, standing.Id, Settings("Project Viewer", FrozenWorld.Test)))) changes.Add(caller.Name);

            if (await IsAllowedAsync(() => TakeAwayAsync(caller, standing.Id)))
            {
                takes.Add(caller.Name);
                standing = (await GiveAsync(Owner, Settings("Project Viewer"), users: [FrozenWorld.Colleague])).Single();
            }

            (await PersonalAsync()).Count.ShouldBe(1, caller.Name);
        }

        gives.ShouldBe(expected, ignoreOrder: true);
        changes.ShouldBe(expected, ignoreOrder: true);
        takes.ShouldBe(expected, ignoreOrder: true);
        lists.ShouldBeSubsetOf([.. expected, "Space Owner on Test", "Space Owner on Shop in Test"]);
        expected.ShouldBeSubsetOf(lists);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhoIsGivenARole_HoldsItOnThatProject_InThoseEnvironments_AndNowhereElse(bool toATeam)
    {
        await SeedAsync();
        if (toATeam) await RunSqlAsync($"DELETE FROM scoped_user_role WHERE team_id = {OrdinaryTeam}; INSERT INTO team_member (team_id, user_id) VALUES ({OrdinaryTeam}, {NewcomerId});");
        (await SeesAsync(Newcomer, FrozenWorld.Shop)).ShouldBeFalse();

        var given = (await GiveAsync(Owner, Settings("Project Deployer", FrozenWorld.Test), users: toATeam ? [] : [NewcomerId], teams: toATeam ? [OrdinaryTeam] : [])).Single();

        (given.UserId, given.TeamId, given.UserRoleName, given.AllEnvironments).ShouldBe((toATeam ? null : NewcomerId, toATeam ? OrdinaryTeam : null, "Project Deployer", false));
        given.HolderName.ShouldBe(toATeam ? "Ordinary team" : $"Caller {NewcomerId}");
        given.EnvironmentIds.ShouldBe([FrozenWorld.Test]);
        (await SeesAsync(Newcomer, FrozenWorld.Shop)).ShouldBeTrue();
        (await SeesAsync(Newcomer, FrozenWorld.Billing)).ShouldBeFalse();
        (await MayDeployAsync(NewcomerId, FrozenWorld.Test)).ShouldBeTrue();
        (await MayDeployAsync(NewcomerId, FrozenWorld.Production)).ShouldBeFalse();
        (await ListAsync(Owner)).ShouldContain(role => role.Id == given.Id);

        await TakeAwayAsync(Owner, given.Id);

        (await SeesAsync(Newcomer, FrozenWorld.Shop)).ShouldBeFalse();
    }

    // Losing the project from its list, by whatever way, must leave the role covering no project instead of every one.
    [Fact]
    public async Task ARoleThatLosesItsProject_CoversNone()
    {
        await SeedAsync();
        await GiveAsync(Owner, Settings("Project Viewer"), users: [NewcomerId]);
        var ofTeam = (await GiveAsync(Owner, Settings("Project Deployer"), teams: [OrdinaryTeam])).Single();

        await RunSqlAsync("DELETE FROM scoped_user_role_project;");
        (await SeesAsync(Newcomer, FrozenWorld.Shop)).ShouldBeFalse();
        (await SeesAsync(Newcomer, FrozenWorld.Billing)).ShouldBeFalse();

        await using var scope = ScopeOf(Owner);
        await scope.Resolve<IMediator>().SendAsync<UpdateRoleScopeCommand, UpdateRoleScopeResponse>(new UpdateRoleScopeCommand { SpaceId = FrozenWorld.Main, TeamId = OrdinaryTeam, ScopedUserRoleId = ofTeam.Id });

        (await Run<SquidDbContext, bool>(db => db.Set<ScopedUserRole>().AsNoTracking().Where(r => r.Id == ofTeam.Id).Select(r => r.LimitedToProjects).SingleAsync())).ShouldBeTrue("the older request that empties the list does not widen it");
    }

    // Project Deployer sees accounts, which the owner of a project does not.
    [Fact]
    public async Task AProjectOwner_LetsOthersDeploy_WithProjectPublisher_NotWithProjectDeployer()
    {
        await SeedAsync();
        await GiveAsync(Owner, Settings("Project Owner"), users: [NewcomerId]);

        await Should.ThrowAsync<PermissionDeniedException>(() => GiveAsync(Newcomer, Settings("Project Deployer"), users: [FrozenWorld.Colleague]));
        var given = (await GiveAsync(Newcomer, Settings("Project Publisher", FrozenWorld.Test), users: [FrozenWorld.Colleague])).Single();

        (given.UserRoleName, given.AllEnvironments).ShouldBe(("Project Publisher", false));
        (await PersonalAsync()).ShouldBe([(NewcomerId, "Project Owner"), (FrozenWorld.Colleague, "Project Publisher")], ignoreOrder: true);
    }

    // R9: whoever lists or counts the owners of a space goes by teams, so a person never holds Space Owner in person.
    [Fact]
    public async Task SpaceOwner_AndRolesOfTheWholeSystem_AreNeverGivenOnAProject()
    {
        await SeedAsync();
        var held = (await GiveAsync(Owner, Settings("Project Viewer"), users: [NewcomerId])).Single();
        var admin = Named("System Administrator on every space");

        foreach (var caller in new[] { Owner, admin, Named("Squid itself") })
        foreach (var role in new[] { "Space Owner", "System Administrator" })
        {
            await Should.ThrowAsync<RoleNotForProjectsException>(() => GiveAsync(caller, Settings(role), users: [FrozenWorld.Colleague]));
            await Should.ThrowAsync<RoleNotForProjectsException>(() => GiveAsync(caller, Settings(role), teams: [OrdinaryTeam]));
            await Should.ThrowAsync<RoleNotForProjectsException>(() => ChangeAsync(caller, held.Id, Settings(role)));
        }

        // The requests about teams do not reach a role that is held by a person.
        await using var scope = ScopeOf(admin);
        await Should.ThrowAsync<Exception>(() => scope.Resolve<IMediator>().SendAsync<UpdateRoleScopeCommand, UpdateRoleScopeResponse>(new UpdateRoleScopeCommand { SpaceId = FrozenWorld.Main, TeamId = OrdinaryTeam, ScopedUserRoleId = held.Id }));

        (await PersonalAsync()).ShouldBe([(NewcomerId, "Project Viewer")]);
    }

    [Fact]
    public async Task TheLastOwner_CanNeitherBeRemovedNorTurnedIntoSomethingLess()
    {
        await SeedAsync();
        await RunSqlAsync($"INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, is_service, created_date, last_modified_date) VALUES (2998, 'left', 'LEFT', 'Left', 'none', false, false, false, now(), now()); INSERT INTO team (id, name, space_id, is_built_in) VALUES (1899, 'Empty team', 1, false);");
        var owner = (await GiveAsync(Owner, Settings("Project Owner"), FrozenWorld.Site, users: [NewcomerId])).Single();
        await GiveAsync(Owner, Settings("Project Owner"), FrozenWorld.Site, users: [2998], teams: [1899]);
        await GiveAsync(Owner, Settings("Project Deployer"), FrozenWorld.Site, teams: [OrdinaryTeam]);

        await RunSqlAsync("UPDATE user_account SET is_disabled = true WHERE id = 2998;");

        await Should.ThrowAsync<LastProjectOwnerException>(() => TakeAwayAsync(Owner, owner.Id, FrozenWorld.Site));
        await Should.ThrowAsync<LastProjectOwnerException>(() => ChangeAsync(Owner, owner.Id, Settings("Project Viewer"), FrozenWorld.Site));
        await Should.ThrowAsync<LastProjectOwnerException>(() => ChangeAsync(Newcomer, owner.Id, Settings("Project Owner", FrozenWorld.Test), FrozenWorld.Site));

        var stays = (await ListAsync(Owner, FrozenWorld.Site)).Single(role => role.Id == owner.Id);
        (stays.UserRoleName, stays.AllEnvironments).ShouldBe(("Project Owner", true));

        await RunSqlAsync("UPDATE user_account SET is_disabled = false WHERE id = 2998;");
        await TakeAwayAsync(Newcomer, owner.Id, FrozenWorld.Site);
        (await SeesAsync(Newcomer, FrozenWorld.Site)).ShouldBeFalse("somebody else is an owner now, so this one may leave");
    }

    // Somebody has to be able to leave the company, so an account is disabled and a team deleted without asking; who is left counts from then on.
    [Fact]
    public async Task WhenAnOwnersTeamIsDeleted_TheOneWhoIsLeftStays()
    {
        await SeedAsync();
        await RunSqlAsync($"INSERT INTO team (id, name, space_id, is_built_in) VALUES (1899, 'Owners', 1, false); INSERT INTO team_member (team_id, user_id) VALUES (1899, {FrozenWorld.UserIdOf(Owner)});");
        var given = await GiveAsync(Owner, Settings("Project Owner"), FrozenWorld.Site, users: [NewcomerId], teams: [1899]);

        await using (var scope = ScopeOf(Owner)) await scope.Resolve<IMediator>().SendAsync<DeleteTeamCommand, DeleteTeamResponse>(new DeleteTeamCommand { SpaceId = FrozenWorld.Main, Id = 1899 });

        await Should.ThrowAsync<LastProjectOwnerException>(() => TakeAwayAsync(Owner, given.Single(role => role.UserId == NewcomerId).Id, FrozenWorld.Site));
        (await ListAsync(Owner, FrozenWorld.Site)).Where(role => role.UserRoleName == "Project Owner").Select(role => role.UserId).ShouldBe([NewcomerId]);
    }

    [Fact]
    public async Task WhatIsDoneOnOneProject_LeavesEveryOtherAssignmentAsItWas()
    {
        await SeedAsync();
        await GiveAsync(Owner, Settings("Project Viewer"), FrozenWorld.Billing, users: [NewcomerId], teams: [OrdinaryTeam]);
        var before = await AssignmentsAsync();

        var given = await GiveAsync(Owner, Settings("Project Viewer", FrozenWorld.Test), users: [NewcomerId], teams: [OrdinaryTeam]);
        (await AssignmentsAsync()).Where(line => given.All(role => !line.StartsWith($"{role.Id}|", StringComparison.Ordinal))).ShouldBe(before);

        foreach (var role in given) await ChangeAsync(Owner, role.Id, Settings("Project Owner"));
        (await AssignmentsAsync()).Where(line => given.All(role => !line.StartsWith($"{role.Id}|", StringComparison.Ordinal))).ShouldBe(before);

        foreach (var role in given) await TakeAwayAsync(Owner, role.Id);
        (await AssignmentsAsync()).ShouldBe(before);
    }

    [Fact]
    public async Task TwoOwnersRemovingEachOtherAtOnce_LeaveOne()
    {
        await SeedAsync();
        await RunSqlAsync($"UPDATE user_account SET is_service = false WHERE id = {FrozenWorld.Colleague};");
        var both = await GiveAsync(Owner, Settings("Project Owner"), FrozenWorld.Site, users: [NewcomerId, FrozenWorld.Colleague]);

        var results = await Task.WhenAll(both.Select(role => Task.Run(async () =>
        {
            try { await TakeAwayAsync(Owner, role.Id, FrozenWorld.Site); return true; }
            catch (LastProjectOwnerException) { return false; }
        })));

        results.Count(removed => removed).ShouldBe(1);
        (await ListAsync(Owner, FrozenWorld.Site)).Count(role => role.UserRoleName == "Project Owner").ShouldBe(1);
    }

    // Somebody who owns the project may not hand out more than that: not a role that does what theirs does not.
    [Fact]
    public async Task AProjectOwner_GivesNoMoreThanTheyHold()
    {
        await SeedAsync();
        await GiveAsync(Owner, Settings("Project Owner"), users: [NewcomerId]);

        (await IsAllowedAsync(() => GiveAsync(Newcomer, Settings("Environment Manager"), users: [FrozenWorld.Colleague]))).ShouldBeFalse();
        (await IsAllowedAsync(() => GiveAsync(Newcomer, Settings("Project Viewer"), FrozenWorld.Billing, users: [FrozenWorld.Colleague]))).ShouldBeFalse();
        (await IsAllowedAsync(() => GiveAsync(Newcomer, Settings("Project Owner"), users: [FrozenWorld.Colleague]))).ShouldBeTrue();
    }

    [Fact]
    public async Task WhoOrWhatDoesNotExistHere_IsNotFound_AndNobodyIsGivenAnything()
    {
        await SeedAsync();
        await RunSqlAsync($"UPDATE user_account SET is_disabled = true WHERE id = {FrozenWorld.Colleague};");

        await Should.ThrowAsync<UserNotFoundException>(() => GiveAsync(Owner, Settings("Project Viewer"), users: [NewcomerId, 987654]));
        await Should.ThrowAsync<UserNotFoundException>(() => GiveAsync(Owner, Settings("Project Viewer"), users: [NewcomerId, FrozenWorld.Colleague]));
        await Should.ThrowAsync<TeamNotFoundException>(() => GiveAsync(Owner, Settings("Project Viewer"), users: [NewcomerId], teams: [987654]));
        await Should.ThrowAsync<TeamNotFoundException>(() => GiveAsync(Owner, Settings("Project Viewer"), users: [NewcomerId], teams: [TeamOfTheOtherSpace]));
        await Should.ThrowAsync<UserRoleNotFoundException>(() => GiveAsync(Owner, new Asked(987654, true, []), users: [NewcomerId]));
        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => GiveAsync(Owner, Settings("Project Viewer", FrozenWorld.OtherEnvironment), users: [NewcomerId]));

        (await PersonalAsync()).ShouldBeEmpty();
    }

    // A role that reaches further than this project is managed where it was given.
    [Fact]
    public async Task ARoleOfAnotherProject_OfSeveral_OfAGroup_OrOfTheWholeSpace_IsNotFoundHere()
    {
        await SeedAsync();
        var billing = (await GiveAsync(Owner, Settings("Project Viewer"), FrozenWorld.Billing, users: [NewcomerId])).Single();
        var several = (await GiveAsync(Owner, Settings("Project Deployer"), teams: [OrdinaryTeam])).Single();
        await RunSqlAsync($"INSERT INTO scoped_user_role_project (scoped_user_role_id, project_id) VALUES ({several.Id}, {FrozenWorld.Billing});");
        var ofShop = (await ListAsync(Owner)).Select(role => role.Id).ToList();
        var elsewhere = new[] { billing.Id, several.Id }.Concat(new[] { "Space Owner on the space", "Space Owner on group Front", "Space Owner on Shop or group Back", "Everywhere on Shop", "Owner of the other space" }.Select(name => FrozenWorld.UserIdOf(Named(name)) * 10)).ToList();

        ofShop.ShouldContain(FrozenWorld.UserIdOf(Named("Space Owner on Shop")) * 10);

        foreach (var id in elsewhere)
        {
            ofShop.ShouldNotContain(id);
            await Should.ThrowAsync<ScopedUserRoleNotFoundException>(() => ChangeAsync(Owner, id, Settings("Project Viewer")));
            await Should.ThrowAsync<ScopedUserRoleNotFoundException>(() => TakeAwayAsync(Owner, id));
        }
    }

    [Fact]
    public async Task TheSameRoleTwice_IsRefused_AndEveryChangeIsInTheHistoryOnce()
    {
        await SeedAsync();
        var role = (await GiveAsync(Owner, Settings("Project Viewer"), users: [NewcomerId, NewcomerId])).Single();
        var other = (await GiveAsync(Owner, Settings("Project Deployer", FrozenWorld.Test), users: [NewcomerId])).Single();

        await Should.ThrowAsync<ProjectRoleAlreadyHeldException>(() => GiveAsync(Owner, Settings("Project Viewer", FrozenWorld.Test), users: [NewcomerId]));
        await Should.ThrowAsync<ProjectRoleAlreadyHeldException>(() => ChangeAsync(Owner, other.Id, Settings("Project Viewer")));

        await ChangeAsync(Owner, role.Id, Settings("Project Viewer"));
        await ChangeAsync(Owner, role.Id, Settings("Project Viewer", FrozenWorld.Production));
        await TakeAwayAsync(Owner, role.Id);

        (await HistoryAsync()).ShouldBe([(null, "Project Viewer"), (null, $"Project Deployer, only in environments {FrozenWorld.Test}"), ("Project Viewer", $"Project Viewer, only in environments {FrozenWorld.Production}"), ($"Project Viewer, only in environments {FrozenWorld.Production}", null)]);
    }

    // All environments have to be asked for; a list that is empty or left out never means them.
    [Theory]
    [InlineData(false, new int[0])]
    [InlineData(false, null)]
    [InlineData(true, new[] { FrozenWorld.Test })]
    public async Task WhereARoleCounts_IsSaidOutright(bool allEnvironments, int[] environments)
    {
        await SeedAsync();
        var held = (await GiveAsync(Owner, Settings("Project Viewer", FrozenWorld.Test), users: [NewcomerId])).Single();
        var asked = new Asked(await RoleAsync("Project Viewer"), allEnvironments, environments?.ToList());

        await Should.ThrowAsync<FluentValidation.ValidationException>(() => GiveAsync(Owner, asked, users: [FrozenWorld.Colleague]));
        await Should.ThrowAsync<FluentValidation.ValidationException>(() => ChangeAsync(Owner, held.Id, asked));

        (await ListAsync(Owner)).Single(role => role.UserId != null).EnvironmentIds.ShouldBe([FrozenWorld.Test]);
    }

    private sealed record Asked(int UserRoleId, bool AllEnvironments, List<int> EnvironmentIds);

    private Asked Settings(string role, params int[] environments) => new(Run<SquidDbContext, int>(db => db.Set<UserRole>().Where(r => r.Name == role).Select(r => r.Id).SingleAsync()).GetAwaiter().GetResult(), environments.Length == 0, environments.ToList());

    // Every role anybody holds, with all it is limited to.
    private Task<List<string>> AssignmentsAsync() => Run<SquidDbContext, List<string>>(db => db.Database.SqlQueryRaw<string>("""
        SELECT concat_ws('|', r.id, 'team ' || r.team_id, 'user ' || r.user_id, 'role ' || r.user_role_id, 'space ' || r.space_id, r.limited_to_projects,
          'projects ' || (SELECT string_agg(project_id::text, ',' ORDER BY project_id) FROM scoped_user_role_project WHERE scoped_user_role_id = r.id),
          'groups ' || (SELECT string_agg(project_group_id::text, ',' ORDER BY project_group_id) FROM scoped_user_role_project_group WHERE scoped_user_role_id = r.id),
          'environments ' || (SELECT string_agg(environment_id::text, ',' ORDER BY environment_id) FROM scoped_user_role_environment WHERE scoped_user_role_id = r.id)) AS "Value"
        FROM scoped_user_role r ORDER BY r.id
        """).ToListAsync());

    private Task<int> RoleAsync(string role) => Run<SquidDbContext, int>(db => db.Set<UserRole>().Where(r => r.Name == role).Select(r => r.Id).SingleAsync());

    private async Task<List<ProjectRoleDto>> GiveAsync(FrozenCaller caller, Asked asked, int project = FrozenWorld.Shop, int[] users = null, int[] teams = null)
    {
        await using var scope = ScopeOf(caller);

        return (await scope.Resolve<IMediator>().SendAsync<AddProjectRolesCommand, AddProjectRolesResponse>(new AddProjectRolesCommand { SpaceId = FrozenWorld.Main, ProjectId = project, UserRoleId = asked.UserRoleId, AllEnvironments = asked.AllEnvironments, EnvironmentIds = asked.EnvironmentIds, UserIds = [.. users ?? []], TeamIds = [.. teams ?? []] })).Data.Roles;
    }

    private async Task<ProjectRoleDto> ChangeAsync(FrozenCaller caller, int id, Asked asked, int project = FrozenWorld.Shop)
    {
        await using var scope = ScopeOf(caller);

        return (await scope.Resolve<IMediator>().SendAsync<UpdateProjectRoleCommand, UpdateProjectRoleResponse>(new UpdateProjectRoleCommand { SpaceId = FrozenWorld.Main, ProjectId = project, ProjectRoleId = id, UserRoleId = asked.UserRoleId, AllEnvironments = asked.AllEnvironments, EnvironmentIds = asked.EnvironmentIds })).Data;
    }

    private async Task TakeAwayAsync(FrozenCaller caller, int id, int project = FrozenWorld.Shop)
    {
        await using var scope = ScopeOf(caller);

        await scope.Resolve<IMediator>().SendAsync<DeleteProjectRoleCommand, DeleteProjectRoleResponse>(new DeleteProjectRoleCommand { SpaceId = FrozenWorld.Main, ProjectId = project, ProjectRoleId = id });
    }

    private async Task<List<ProjectRoleDto>> ListAsync(FrozenCaller caller, int project = FrozenWorld.Shop)
    {
        await using var scope = ScopeOf(caller);

        return (await scope.Resolve<IMediator>().RequestAsync<ListProjectRolesRequest, ListProjectRolesResponse>(new ListProjectRolesRequest { SpaceId = FrozenWorld.Main, ProjectId = project, Take = 500 })).Data.Items;
    }

    private async Task<bool> SeesAsync(FrozenCaller caller, int project)
    {
        await using var scope = ScopeOf(caller);

        return await IsAllowedAsync(() => scope.Resolve<IMediator>().RequestAsync<GetProjectRequest, GetProjectResponse>(new GetProjectRequest { SpaceId = FrozenWorld.Main, Id = project }));
    }

    private Task<bool> MayDeployAsync(int userId, int environment) => Run<IAuthorizationService, bool>(async authorization => (await authorization.CheckPermissionAsync(new PermissionCheckRequest { UserId = userId, SpaceId = FrozenWorld.Main, Permission = Permission.DeploymentCreate, ProjectId = FrozenWorld.Shop, EnvironmentId = environment })).IsAuthorized);

    private static async Task<bool> IsAllowedAsync(Func<Task> ask)
    {
        try
        {
            await ask();

            return true;
        }
        catch (Exception ex) when (ex is PermissionDeniedException or ResourceInUngrantedSpaceException)
        {
            return false;
        }
    }

    private static FrozenCaller Named(string name) => FrozenCallers.All.Single(caller => caller.Name == name);

    private async Task<List<(int UserId, string Role)>> PersonalAsync() => (await Run<SquidDbContext, List<ValueTuple<int, string>>>(async db => (await (from held in db.Set<ScopedUserRole>() join role in db.Set<UserRole>() on held.UserRoleId equals role.Id where held.UserId != null orderby held.Id select new { held.UserId, role.Name }).ToListAsync()).Select(r => (r.UserId.Value, r.Name)).ToList())).ToList();

    private async Task<List<(string Old, string New)>> HistoryAsync()
    {
        var events = await Run<SquidDbContext, List<Event>>(db => db.Set<Event>().AsNoTracking().Where(e => e.Id >= FrozenWorld.FirstIdMadeLater).OrderBy(e => e.Id).ToListAsync());

        return events.SelectMany(e => JsonDocument.Parse(e.ReferencesJson).RootElement.GetProperty("Changes").EnumerateArray()).Select(change => (Text(change, "OldValue"), Text(change, "NewValue"))).ToList();
    }

    private static string Text(JsonElement change, string name) => change.TryGetProperty(name, out var value) ? value.GetString() : null;
}
