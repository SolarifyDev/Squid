using System.Linq;
using System.Text.Json;
using Mediator.Net;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// Who can see a project, asked from its side, against what authorization decides person by person: every caller of <see cref="FrozenWorld"/>, and people with roles of their own, on every project
/// and with every setting. The two are written separately, so this is what keeps them the same.
/// </summary>
public class ProjectPeopleTests : FrozenWorldTestBase<ProjectPeopleTests>
{
    private const int TeamWithoutRole = 2811, Guest = 2801, InPerson = 2802, Disabled = 2803, LostTheirProject = 2804, Administrator = 2805, System = 2806, ManagesServers = 2807, ManagesServersThroughATeam = 2808, InBothWays = 2809, OnlySees = 2810, OnlySeesShop = 2811, OnlyAdministers = 2812, InEachEnvironment = 2813;

    private static readonly FrozenCaller Owner = Named("Space Owner on the space");
    private static readonly FrozenCaller Viewer = Named("Project Viewer on the space");

    public ProjectPeopleTests() : base("ProjectPeople", "squid_it_project_people")
    {
    }

    [Fact]
    public async Task ThePeople_AndWhatWouldChange_AreWhatAuthorizationDecidesForEachOfThem()
    {
        await SeedPeopleAsync();

        foreach (var (project, group) in new[] { (FrozenWorld.Shop, FrozenWorld.Front), (FrozenWorld.Billing, FrozenWorld.Back), (FrozenWorld.Site, FrozenWorld.Front) })
        {
            var decided = new Dictionary<ProjectAccess, Dictionary<int, string>>();

            foreach (var access in Enum.GetValues<ProjectAccess>())
            {
                await SetAsync(project, access);
                decided[access] = await DecidedAsync(project, group);
            }

            foreach (var now in Enum.GetValues<ProjectAccess>())
            {
                await SetAsync(project, now);
                var people = await PeopleAsync(project);
                Lines(people.Select(p => (p.UserId, Abilities(p.Roles, p.AsMember)))).ShouldBe(Lines(decided[now]), $"project {project}, {now}");
                people.ShouldAllBe(p => p.AsMember.All(added => !Words(Abilities(p.Roles, new())).Contains($"{added}@{MadeLater}")), $"project {project}, {now}: membership adds nothing that a role gives everywhere");

                foreach (var then in Enum.GetValues<ProjectAccess>()) ShouldBeWhatChanges(await ChangesAsync(project, then), decided[now], decided[then], $"project {project}, {now} to {then}");
            }
        }
    }

    private static void ShouldBeWhatChanges(List<ProjectAccessChangeDto> changes, Dictionary<int, string> before, Dictionary<int, string> after, string what)
    {
        changes.Where(c => c.SeesItNow && !c.WouldSeeIt).Select(c => c.UserId).ShouldBe(before.Keys.Except(after.Keys), ignoreOrder: true, customMessage: $"{what}: lose it");
        changes.Where(c => !c.SeesItNow && c.WouldSeeIt).Select(c => c.UserId).ShouldBe(after.Keys.Except(before.Keys), ignoreOrder: true, customMessage: $"{what}: gain it");
        before.Keys.Intersect(after.Keys).Where(id => before[id] != after[id]).ShouldBeSubsetOf(changes.Where(c => c.SeesItNow && c.WouldSeeIt).Select(c => c.UserId), $"{what}: may do more or less");
        changes.ShouldAllBe(c => c.SeesItNow != c.WouldSeeIt || (c.SeesItNow && c.LostRoles.Count + c.GainedRoles.Count + c.LostAsMember.Count + c.GainedAsMember.Count > 0), $"{what}: nobody is named for nothing");

        foreach (var change in changes)
        {
            var (could, may) = (Words(before.GetValueOrDefault(change.UserId)), Words(after.GetValueOrDefault(change.UserId)));

            could.Except(may).ShouldBeSubsetOf(Words(Abilities(change.LostRoles, change.LostAsMember)), $"{what}: {NameOf(change.UserId)} loses");
            may.Except(could).ShouldBeSubsetOf(Words(Abilities(change.GainedRoles, change.GainedAsMember)), $"{what}: {NameOf(change.UserId)} gains");
            change.LostAsMember.ShouldBeSubsetOf(Permissions(could.Except(may)), $"{what}: {NameOf(change.UserId)} loses as a member");
            change.GainedAsMember.ShouldBeSubsetOf(Permissions(may.Except(could)), $"{what}: {NameOf(change.UserId)} gains as a member");
        }
    }

    [Fact]
    public async Task EachPerson_ComesWithTheRolesThatCount_AndWhereTheyComeFrom()
    {
        await SeedPeopleAsync();

        var guest = (await PeopleAsync(FrozenWorld.Shop)).Single(p => p.UserId == Guest);
        guest.Roles.Single().ShouldSatisfyAllConditions(r => r.UserRoleName.ShouldBe("Project Deployer"), r => r.TeamId.ShouldBeNull(), r => r.NamesTheProject.ShouldBeTrue(), r => r.AllEnvironments.ShouldBeFalse(), r => r.EnvironmentIds.ShouldBe([FrozenWorld.Test]), r => r.Permissions.ShouldContain(nameof(Permission.DeploymentCreate)));

        var viewer = (await PeopleAsync(FrozenWorld.Shop)).Single(p => p.UserId == FrozenWorld.UserIdOf(Viewer));
        viewer.Roles.Single().ShouldSatisfyAllConditions(r => r.UserRoleName.ShouldBe("Project Viewer"), r => r.TeamName.ShouldBe($"Team {r.TeamId}"), r => r.NamesTheProject.ShouldBeFalse(), r => r.AllEnvironments.ShouldBeTrue());
        (await ChangesAsync(FrozenWorld.Shop, ProjectAccess.Private)).Single(c => c.UserId == viewer.UserId).LostRoles.Select(r => r.Id).ShouldBe(viewer.Roles.Select(r => r.Id));

        var administrator = (await PeopleAsync(FrozenWorld.Shop)).Single(p => p.UserId == Administrator);
        administrator.Roles.Single().ShouldSatisfyAllConditions(r => r.Permissions.ShouldContain(nameof(Permission.AdministerSystem)), r => r.AllEnvironments.ShouldBeTrue("nothing limits an administrator"), r => r.NamesTheProject.ShouldBeFalse());

        var both = (await ChangesAsync(FrozenWorld.Shop, ProjectAccess.Private)).Single(c => c.UserId == InBothWays);
        (both.SeesItNow, both.WouldSeeIt, both.LostRoles.Single().UserRoleName, both.GainedRoles.Count).ShouldBe((true, true, "Project Contributor", 0));

        await SetAsync(FrozenWorld.Billing, ProjectAccess.Open);
        var onBilling = (await PeopleAsync(FrozenWorld.Billing)).ToDictionary(p => p.UserId);
        (onBilling[InMemberOnly].Roles.Count, string.Join(" ", onBilling[InMemberOnly].AsMember)).ShouldBe((0, "ProjectView ReleaseView DeploymentView"));
        (onBilling[OnlySees].Roles.Single().UserRoleName, string.Join(" ", onBilling[OnlySees].AsMember)).ShouldBe(("Only sees projects", "ReleaseView DeploymentView"));
        onBilling[viewer.UserId].AsMember.ShouldBeEmpty("their role allows all of it");
        (onBilling[InEachEnvironment].Roles.Count, string.Join(" ", onBilling[InEachEnvironment].AsMember)).ShouldBe((2, "ProjectView ReleaseView DeploymentView"), "an environment made later is in neither role");
        (await ChangesAsync(FrozenWorld.Billing, ProjectAccess.FollowsSpace)).ShouldNotContain(c => c.UserId == viewer.UserId);
    }

    [Fact]
    public async Task APage_ComesByName_AndCountsEverybody()
    {
        await SeedPeopleAsync();
        var all = await PeopleAsync(FrozenWorld.Shop);
        var changes = await ChangesAsync(FrozenWorld.Shop, ProjectAccess.Private);

        all.Select(p => p.Name).ShouldBe(all.Select(p => p.Name).Order(StringComparer.InvariantCulture));

        var page = await AskPeopleAsync(FrozenWorld.Shop, 2, 3);
        page.TotalCount.ShouldBe(all.Count);
        page.Items.Select(p => p.UserId).ShouldBe(all.Skip(2).Take(3).Select(p => p.UserId));

        var changed = await AskChangesAsync(FrozenWorld.Shop, ProjectAccess.Private, 1, 2);
        changed.TotalCount.ShouldBe(changes.Count);
        changed.Items.Select(p => p.UserId).ShouldBe(changes.Skip(1).Take(2).Select(p => p.UserId));
    }

    // Everybody there is, whether the list names them or not: asked about alone, each gets what the list says of them.
    [Fact]
    public async Task OnePerson_IsAnsweredWhatTheListSaysOfThem()
    {
        await SeedPeopleAsync();
        await SetAsync(FrozenWorld.Billing, ProjectAccess.Open);

        var people = (await PeopleAsync(FrozenWorld.Billing)).ToDictionary(p => p.UserId, p => JsonSerializer.Serialize(p));
        var changes = (await ChangesAsync(FrozenWorld.Billing, ProjectAccess.Private)).ToDictionary(c => c.UserId, c => JsonSerializer.Serialize(c));
        var everybody = await Run<SquidDbContext, List<int>>(async db => (await db.Set<UserAccount>().AsNoTracking().ToListAsync()).Select(u => u.Id).ToList());

        foreach (var userId in everybody.Append(987654))
        {
            var (person, change) = (await AskPeopleAsync(FrozenWorld.Billing, 0, 30, userId), await AskChangesAsync(FrozenWorld.Billing, ProjectAccess.Private, 0, 30, userId));

            person.Items.Select(p => JsonSerializer.Serialize(p)).ShouldBe(people.Where(p => p.Key == userId).Select(p => p.Value), NameOf(userId));
            change.Items.Select(c => JsonSerializer.Serialize(c)).ShouldBe(changes.Where(c => c.Key == userId).Select(c => c.Value), NameOf(userId));
            (person.TotalCount, change.TotalCount).ShouldBe((person.Items.Count, change.Items.Count));
        }

        people.Count.ShouldBeInRange(2, everybody.Count - 1);
        changes.Count.ShouldBeInRange(2, everybody.Count - 1);
    }

    private static int InMemberOnly => FrozenWorld.UserIdOf(FrozenCallers.All.Single(caller => caller.HasTeamWithoutRole));

    private async Task SeedPeopleAsync()
    {
        await SeedAsync();
        await RunSqlAsync($"""
            INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, is_service, created_date, last_modified_date)
              SELECT id, 'person' || id, 'PERSON' || id, 'Person ' || id, 'none', id = {Disabled}, id = {System}, false, now(), now() FROM generate_series({Guest}, {InEachEnvironment}) id;
            INSERT INTO user_role (name, is_built_in) VALUES ('Only sees projects', false), ('Only administers', false);
            INSERT INTO user_role_permission (user_role_id, permission) SELECT id, CASE name WHEN 'Only administers' THEN 'AdministerSystem' ELSE 'ProjectView' END FROM user_role WHERE name LIKE 'Only %';
            INSERT INTO scoped_user_role (id, user_id, user_role_id, space_id, limited_to_projects) SELECT v.id, v.user_id, role.id, 1, v.limited FROM (VALUES
              (2901, {Guest}, 'Project Deployer', true), (2902, {InPerson}, 'Project Contributor', false), (2903, {Disabled}, 'Project Viewer', false), (2904, {LostTheirProject}, 'Project Viewer', true), (2906, {System}, 'Project Viewer', false),
              (2907, {ManagesServers}, 'Environment Manager', false), (2908, {InBothWays}, 'Project Contributor', false), (2909, {InBothWays}, 'Project Viewer', true),
              (2911, {OnlySees}, 'Only sees projects', false), (2912, {OnlySeesShop}, 'Only sees projects', true),
              (2914, {InEachEnvironment}, 'Project Viewer', false), (2915, {InEachEnvironment}, 'Project Viewer', false)) v (id, user_id, name, limited) JOIN user_role role ON role.name = v.name;
            INSERT INTO scoped_user_role (id, user_id, user_role_id) SELECT 2905, {Administrator}, id FROM user_role WHERE name = 'System Administrator' UNION SELECT 2913, {OnlyAdministers}, id FROM user_role WHERE name = 'Only administers';
            INSERT INTO scoped_user_role_project (scoped_user_role_id, project_id) VALUES (2901, {FrozenWorld.Shop}), (2905, {FrozenWorld.Billing}), (2909, {FrozenWorld.Shop}), (2912, {FrozenWorld.Shop});
            INSERT INTO team (id, name, space_id) VALUES (2810, 'Of no space', 0), ({TeamWithoutRole}, 'Without a role', 1);
            INSERT INTO team_member (team_id, user_id) VALUES (2810, {ManagesServersThroughATeam}), ({TeamWithoutRole}, {OnlySeesShop}), ({TeamWithoutRole}, {OnlyAdministers});
            INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) SELECT 2910, 2810, id, 1 FROM user_role WHERE name = 'Environment Manager';
            INSERT INTO scoped_user_role_environment (scoped_user_role_id, environment_id) VALUES (2901, {FrozenWorld.Test}), (2905, {FrozenWorld.Test}), (2913, {FrozenWorld.Test}), (2914, {FrozenWorld.Test}), (2915, {FrozenWorld.Production});
            """);
    }

    private Task SetAsync(int project, ProjectAccess access) => RunSqlAsync($"DELETE FROM project_access WHERE project_id = {project};" + (access == ProjectAccess.FollowsSpace ? "" : FrozenWorld.AccessSql(project, access)));

    // Everybody who sees the project, with every permission they hold on it, and where.
    private async Task<Dictionary<int, string>> DecidedAsync(int project, int group)
    {
        var decided = new Dictionary<int, string>();

        foreach (var userId in FrozenCallers.All.Where(caller => !caller.IsInternal && !caller.IsUnidentified).Select(FrozenWorld.UserIdOf).Concat([FrozenWorld.Colleague, Guest, InPerson, LostTheirProject, Administrator, ManagesServers, ManagesServersThroughATeam, InBothWays, OnlySees, OnlySeesShop, OnlyAdministers, InEachEnvironment]))
        {
            var held = await HeldAsync(userId, project, group);

            if (held.Contains(nameof(Permission.ProjectView))) decided[userId] = string.Join(" ", held);
        }

        return decided;
    }

    private Task<List<string>> HeldAsync(int userId, int project, int group) => Run<ILifetimeScope, List<string>>(async scope =>
    {
        var (authorization, access) = (scope.Resolve<IAuthorizationService>(), scope.Resolve<IProjectAccessReader>());
        var held = new List<string>();

        foreach (var permission in OnProjects)
        {
            var grants = new PermissionGrants(permission, await authorization.GetScopeGrantsAsync(new ResourceScopeRequest { UserId = userId, SpaceId = FrozenWorld.Main, Permission = permission }));

            var levels = await access.GetLevelsAsync([grants], [new ResourceScopeTarget(project, group)], CancellationToken.None);

            held.AddRange(Environments.Where(environment => ResourceScopeRules.Covers(grants.Grants, [new ResourceScopeTarget(project, group, environment)], levels)).Select(environment => Word(permission, environment)));
        }

        return held;
    });

    private static readonly Permission[] OnProjects = [Permission.ProjectView, Permission.ProjectEdit, Permission.ProjectDelete, Permission.ProjectAccessEdit, Permission.ProcessEdit, Permission.VariableView, Permission.VariableEdit, Permission.ReleaseView, Permission.ReleaseCreate, Permission.DeploymentView, Permission.DeploymentCreate];

    private const int MadeLater = 299;

    // Naming none, each there is, and one that is made later.
    private static readonly int?[] Environments = [null, FrozenWorld.Test, FrozenWorld.Production, MadeLater];

    private static string Word(Permission permission, int? environment) => environment == null ? permission.ToString() : $"{permission}@{environment}";

    private static string Abilities(List<ProjectAccessSourceDto> roles, List<string> asMember)
    {
        bool Allowed(Permission permission, int? environment) => asMember.Contains(permission.ToString()) || roles.Any(role =>
            role.Permissions.Contains(nameof(Permission.AdministerSystem)) || (role.Permissions.Contains(permission.ToString()) && (environment == null || role.AllEnvironments || role.EnvironmentIds.Contains(environment.Value))));

        return string.Join(" ", OnProjects.SelectMany(permission => Environments.Where(environment => Allowed(permission, environment)).Select(environment => Word(permission, environment))));
    }

    private static string[] Words(string abilities) => abilities?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static IEnumerable<string> Permissions(IEnumerable<string> words) => words.Select(word => word.Split('@')[0]).Distinct();

    private static string Lines(Dictionary<int, string> people) => Lines(people.Select(p => (p.Key, p.Value)));

    private static string Lines(IEnumerable<(int UserId, string What)> people) => string.Join("\n", people.OrderBy(p => p.UserId).Select(p => $"{NameOf(p.UserId)}: {p.What}"));

    private static string NameOf(int userId) => FrozenCallers.All.FirstOrDefault(caller => FrozenWorld.UserIdOf(caller) == userId)?.Name ?? $"person {userId}";

    private async Task<List<ProjectPersonDto>> PeopleAsync(int project) => (await AskPeopleAsync(project, 0, 500)).Items;

    private async Task<List<ProjectAccessChangeDto>> ChangesAsync(int project, ProjectAccess access) => (await AskChangesAsync(project, access, 0, 500)).Items;

    private async Task<Squid.Message.Response.PagedResult<ProjectPersonDto>> AskPeopleAsync(int project, int skip, int take, int? userId = null)
    {
        await using var scope = ScopeOf(Owner);

        return (await scope.Resolve<IMediator>().RequestAsync<ListProjectPeopleRequest, ListProjectPeopleResponse>(new ListProjectPeopleRequest { SpaceId = FrozenWorld.Main, ProjectId = project, Skip = skip, Take = take, UserId = userId })).Data;
    }

    private async Task<Squid.Message.Response.PagedResult<ProjectAccessChangeDto>> AskChangesAsync(int project, ProjectAccess access, int skip, int take, int? userId = null)
    {
        await using var scope = ScopeOf(Owner);

        return (await scope.Resolve<IMediator>().RequestAsync<ListProjectAccessChangesRequest, ListProjectAccessChangesResponse>(new ListProjectAccessChangesRequest { SpaceId = FrozenWorld.Main, ProjectId = project, Access = access, Skip = skip, Take = take, UserId = userId })).Data;
    }

    private static FrozenCaller Named(string name) => FrozenCallers.All.Single(caller => caller.Name == name);
}
